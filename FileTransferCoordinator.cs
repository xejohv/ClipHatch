using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace TailClip;

/// Runs chunked, targeted file transfers over the sync transport. The sender streams each file
/// off disk in fixed-size chunks with a small acknowledgement window (so a slow peer applies
/// backpressure instead of ballooning transport buffers), and the receiver streams chunks straight
/// to disk, verifying each file's SHA-256 before anything touches the clipboard. Neither side ever
/// holds more than a few chunks in memory, so there is no file-size limit.
internal sealed class FileTransferCoordinator : IDisposable
{
    public const int ChunkBytes = 1024 * 1024;
    private const int WindowChunks = 4;
    private const int MaxFilesPerTransfer = 200;
    private static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(30);

    public event Action<FileTransferMessage>? MessageReady;
    /// Emits a "chunk" as its metadata (with DataBase64 null) plus the raw bytes, for the caller to
    /// ship as a binary BulkFrame. Chunks are 1 MiB and sent back to back, so keeping them off the
    /// base64+JSON envelope path is the whole point; every other file message stays on MessageReady.
    public event Action<FileTransferMessage, byte[]>? ChunkReady;
    public event Action<string>? StatusChanged;
    /// Fires when an incoming transfer completed and verified; carries the received files' paths.
    public event Action<List<string>, long>? FilesReceived;
    /// <summary>超过 10 MB 的传输不再自动接收：只发一条待接收信息，等用户点击。</summary>
    public event Action<PendingOffer>? OfferReceived;
    /// <summary>接收进度（transferId, 0-100），用于在面板那一行上画进度条。</summary>
    public event Action<string, int>? ReceiveProgress;
    /// <summary>接收完成（transferId, 文件路径, 总字节），用于把面板那一行标成已接收。</summary>
    public event Action<string, List<string>, long>? TransferCompleted;
    /// <summary>待接收的 offer 被发送端撤回（超时或被新的一次复制覆盖），面板要把那一行删掉。</summary>
    public event Action<string>? OfferWithdrawn;
    /// <summary>本机发出的传输结束（对方收完或被取消），面板要把"已发出"那一行收掉。</summary>
    public event Action<string>? OutgoingFinished;

    private readonly object sync = new();
    private string deviceId = "";
    private string receiveRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TailClip", "Received");
    private OutgoingTransfer? outgoing;
    private readonly Dictionary<string, IncomingTransfer> incoming = [];
    private readonly Dictionary<string, PendingOffer> pendingOffers = [];
    private static readonly TimeSpan OfferTimeout = TimeSpan.FromMinutes(30);

    internal sealed class PendingOffer
    {
        public required string TransferId { get; init; }
        public required string Origin { get; init; }
        public required List<FileTransferFileInfo> Files { get; init; }
        public long TotalBytes { get; init; }
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    }
    private System.Threading.Timer? watchdog;
    private bool disposed;

    private sealed class OutgoingTransfer
    {
        public string TransferId { get; } = Guid.NewGuid().ToString("N");
        public required string Target { get; init; }
        public required string TargetName { get; init; }
        public required List<(string Path, FileTransferFileInfo Info)> Files { get; init; }
        public long TotalBytes { get; set; }
        public bool Accepted { get; set; }
        public int FileIndex { get; set; }
        public long BytesSentOfCurrentFile { get; set; }
        public FileStream? Stream { get; set; }
        public IncrementalHash Hasher { get; set; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public int NextChunkIndex { get; set; }
        public int LastAckedChunkIndex { get; set; } = -1;
        // Cumulative transfer bytes after each sent chunk, indexed by chunk index, so an ack can
        // be translated into confirmed progress.
        public List<long> CumulativeBytesByChunk { get; } = [];
        public bool FinishedSending { get; set; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
        public int LastReportedPercent { get; set; } = -1;
    }

    private sealed class IncomingTransfer
    {
        public required string TransferId { get; init; }
        public required string Origin { get; init; }
        public required string Directory { get; init; }
        public required List<FileTransferFileInfo> Files { get; init; }
        public long TotalBytes { get; set; }
        public int FileIndex { get; set; }
        public long BytesWrittenOfCurrentFile { get; set; }
        public long TotalBytesWritten { get; set; }
        public FileStream? Stream { get; set; }
        public IncrementalHash Hasher { get; set; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public int ExpectedChunkIndex { get; set; }
        public List<string> WrittenPaths { get; } = [];
        public DateTimeOffset LastActivity { get; set; } = DateTimeOffset.UtcNow;
        public int LastReportedPercent { get; set; } = -1;
        public bool Paused { get; set; }
        public int LastChunkIndex { get; set; } = -1;
    }

    // MARK: Public entry points

    /// Must be called before any transfer so replies (accept/ack/done) carry this device's id as
    /// their origin — the receiver side speaks first the moment an offer arrives.
    public void Configure(string deviceId)
    {
        lock (sync)
        {
            this.deviceId = deviceId;
        }
    }

    /// <summary>接收文件的落盘根目录，由配置里的"缓存/接收目录"决定。</summary>
    public void SetReceiveRoot(string root)
    {
        lock (sync)
        {
            receiveRoot = string.IsNullOrWhiteSpace(root) ? receiveRoot : root;
        }
    }

    /// Packages the given local files and offers them to target. One outgoing transfer runs at a
    /// time; starting a new one while another is active is refused so its progress reporting stays
    /// unambiguous.
    public string? SendFiles(List<string> paths, string target, string targetName)
    {
        lock (sync)
        {
            if (outgoing is { } busy)
            {
                if (busy.Accepted)
                {
                    StatusChanged?.Invoke(AppText.Text("status.fileTransferBusy"));
                    return null;
                }
                // 上一条 offer 还没被对方点接收：直接作废改发新的。
                // 否则连着复制几次文件，后面几次都被当成"忙"静默丢掉，对端永远看不到。
                Send("cancel", busy.TransferId, busy.Target, reason: "superseded");
                FinishOutgoing(busy, failure: null);
            }

            var files = new List<(string Path, FileTransferFileInfo Info)>();
            foreach (var path in paths.Take(MaxFilesPerTransfer))
            {
                if (!File.Exists(path))
                {
                    StatusChanged?.Invoke(AppText.Text("status.folderUnsupported"));
                    return null;
                }
                var name = SafeFileName(Path.GetFileName(path), $"clipboard-file-{files.Count + 1}");
                files.Add((path, new FileTransferFileInfo { Name = name, Size = new FileInfo(path).Length }));
            }
            if (files.Count == 0)
            {
                StatusChanged?.Invoke(AppText.Text("status.copyFilesFirst"));
                return null;
            }

            var transfer = new OutgoingTransfer
            {
                Target = target,
                TargetName = targetName,
                Files = files,
                TotalBytes = files.Sum(f => f.Info.Size)
            };
            outgoing = transfer;
            StartWatchdogIfNeeded();
            Diag.Write($"offer queued target='{target}' files={files.Count} total={transfer.TotalBytes}");
            Send("offer", transfer.TransferId, target, files: files.Select(f => f.Info).ToList());
            StatusChanged?.Invoke(AppText.Text("status.fileTransferStarted"));
            return transfer.TransferId;
        }
    }

    public void Handle(FileTransferMessage message)
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            switch (message.Kind)
            {
                case "offer":
                    HandleOffer(message);
                    break;
                case "accept":
                    HandleAccept(message);
                    break;
                case "chunk":
                    // Chunks now arrive as binary BulkFrames via HandleChunk(message, data); a
                    // "chunk" on the JSON path is a stale or hostile peer and is ignored.
                    break;
                case "ack":
                    HandleAck(message);
                    break;
                case "fileDone":
                    HandleFileDone(message);
                    break;
                case "done":
                    HandleDone(message);
                    break;
                case "cancel":
                    HandleCancel(message);
                    break;
            }
        }
    }

    /// Drops every transfer without notifying peers — used when the transport restarts or stops,
    /// at which point the peers are unreachable anyway and their own watchdogs will clean up.
    public void CancelAll()
    {
        lock (sync)
        {
            if (outgoing is { } transfer)
            {
                FinishOutgoing(transfer, failure: null);
            }
            foreach (var incomingTransfer in incoming.Values.ToList())
            {
                AbortIncoming(incomingTransfer, notifyPeer: false, failure: null);
            }
            StopWatchdogIfIdle();
        }
    }

    /// <summary>
    /// 用户点面板「清空」：撤销所有待接收的 offer、中止进行中的收发，并对端各发一条 cancel，
    /// 让对面的行跟着消失，而不是留一行幽灵等到 30 分钟超时。
    /// </summary>
    public void ClearAllTransfers()
    {
        lock (sync)
        {
            if (outgoing is { } transfer)
            {
                if (!transfer.Accepted)
                {
                    Send("cancel", transfer.TransferId, transfer.Target, reason: "cleared by user");
                }
                FinishOutgoing(transfer, failure: null);
            }
            foreach (var offer in pendingOffers.Values.ToList())
            {
                Send("cancel", offer.TransferId, offer.Origin, reason: "cleared by user");
            }
            pendingOffers.Clear();
            foreach (var incomingTransfer in incoming.Values.ToList())
            {
                AbortIncoming(incomingTransfer, notifyPeer: true, failure: null);
            }
            StopWatchdogIfIdle();
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
        }
        CancelAll();
    }

    // MARK: Sender side

    private void HandleAccept(FileTransferMessage message)
    {
        if (outgoing is not { } transfer || transfer.TransferId != message.TransferId || transfer.Accepted)
        {
            return;
        }
        transfer.Accepted = true;
        transfer.LastActivity = DateTimeOffset.UtcNow;
        Pump(transfer);
    }

    private void HandleAck(FileTransferMessage message)
    {
        if (outgoing is not { } transfer
            || transfer.TransferId != message.TransferId
            || message.ChunkIndex is not { } chunkIndex
            || chunkIndex <= transfer.LastAckedChunkIndex
            || chunkIndex >= transfer.NextChunkIndex)
        {
            return;
        }
        transfer.LastAckedChunkIndex = chunkIndex;
        transfer.LastActivity = DateTimeOffset.UtcNow;
        ReportSendProgress(transfer);
        Pump(transfer);
    }

    private void HandleDone(FileTransferMessage message)
    {
        if (outgoing is not { } transfer || transfer.TransferId != message.TransferId)
        {
            return;
        }
        FinishOutgoing(transfer, failure: null);
        StatusChanged?.Invoke(AppText.Format("status.filesSent", transfer.TargetName));
    }

    /// Sends chunks until the acknowledgement window is full or every file has been read. Called
    /// again on each ack, so throughput self-paces to whatever the receiver confirms.
    private void Pump(OutgoingTransfer transfer)
    {
        if (!ReferenceEquals(outgoing, transfer) || !transfer.Accepted || transfer.FinishedSending)
        {
            return;
        }

        while (transfer.NextChunkIndex - transfer.LastAckedChunkIndex - 1 < WindowChunks)
        {
            if (transfer.FileIndex >= transfer.Files.Count)
            {
                transfer.FinishedSending = true;
                return;
            }

            var file = transfer.Files[transfer.FileIndex];
            try
            {
                if (transfer.Stream is null)
                {
                    transfer.Stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    transfer.Hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    transfer.BytesSentOfCurrentFile = 0;
                }

                var buffer = new byte[ChunkBytes];
                var read = transfer.Stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    // End of file: its byte count must match what the offer declared, otherwise
                    // the file changed on disk mid-transfer and the receiver's bookkeeping is off.
                    if (transfer.BytesSentOfCurrentFile != file.Info.Size)
                    {
                        throw new InvalidOperationException($"file changed while sending: {file.Info.Name}");
                    }
                    transfer.Stream.Dispose();
                    transfer.Stream = null;
                    var digest = Convert.ToHexString(transfer.Hasher.GetHashAndReset()).ToLowerInvariant();
                    Send("fileDone", transfer.TransferId, transfer.Target, fileIndex: transfer.FileIndex, sha256: digest);
                    transfer.FileIndex++;
                    continue;
                }

                if (transfer.BytesSentOfCurrentFile + read > file.Info.Size)
                {
                    throw new InvalidOperationException($"file changed while sending: {file.Info.Name}");
                }
                transfer.Hasher.AppendData(buffer, 0, read);
                transfer.BytesSentOfCurrentFile += read;
                var cumulative = (transfer.CumulativeBytesByChunk.Count > 0 ? transfer.CumulativeBytesByChunk[^1] : 0) + read;
                transfer.CumulativeBytesByChunk.Add(cumulative);
                var chunk = new byte[read];
                Array.Copy(buffer, 0, chunk, 0, read);
                ChunkReady?.Invoke(
                    new FileTransferMessage
                    {
                        Type = "file",
                        Origin = deviceId,
                        Target = transfer.Target,
                        Kind = "chunk",
                        TransferId = transfer.TransferId,
                        FileIndex = transfer.FileIndex,
                        ChunkIndex = transfer.NextChunkIndex,
                        SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
                    },
                    chunk);
                transfer.NextChunkIndex++;
            }
            catch (Exception ex)
            {
                Send("cancel", transfer.TransferId, transfer.Target, reason: ex.Message);
                FinishOutgoing(transfer, failure: ex.Message);
                return;
            }
        }
    }

    private void ReportSendProgress(OutgoingTransfer transfer)
    {
        if (transfer.TotalBytes <= 0 || transfer.LastAckedChunkIndex < 0)
        {
            return;
        }
        var ackedBytes = transfer.CumulativeBytesByChunk[transfer.LastAckedChunkIndex];
        var percent = (int)(ackedBytes * 100 / transfer.TotalBytes);
        if (percent == transfer.LastReportedPercent)
        {
            return;
        }
        transfer.LastReportedPercent = percent;
        StatusChanged?.Invoke(AppText.Format("status.fileSendProgress", transfer.TargetName, percent));
    }

    private void FinishOutgoing(OutgoingTransfer transfer, string? failure)
    {
        if (!ReferenceEquals(outgoing, transfer))
        {
            return;
        }
        transfer.Stream?.Dispose();
        transfer.Stream = null;
        outgoing = null;
        if (failure is not null)
        {
            StatusChanged?.Invoke(AppText.Format("status.fileTransferFailed", failure));
        }
        OutgoingFinished?.Invoke(transfer.TransferId);
        StopWatchdogIfIdle();
    }

    // MARK: Receiver side

    private void HandleOffer(FileTransferMessage message)
    {
        if (incoming.ContainsKey(message.TransferId)
            || message.Files is not { Count: > 0 and <= MaxFilesPerTransfer } files
            || files.Any(f => f.Size < 0))
        {
            return;
        }

        Diag.Write($"offer pendant added transfer={message.TransferId}");
        // 图片与文件一律不自动落盘：先挂一条待接收，等用户点那行文字再传。
        var offer = new PendingOffer
        {
            TransferId = message.TransferId,
            Origin = message.Origin,
            Files = files,
            TotalBytes = files.Sum(f => f.Size)
        };
        pendingOffers[message.TransferId] = offer;
        StartWatchdogIfNeeded();
        OfferReceived?.Invoke(offer);
    }

    /// <summary>用户点"接收"后才真正开始收流。</summary>
    public void AcceptOffer(string transferId)
    {
        lock (sync)
        {
            if (!pendingOffers.Remove(transferId, out var offer))
            {
                return;
            }
            StartIncoming(offer.TransferId, offer.Origin, offer.Files, offer.TotalBytes);
        }
    }

    /// <summary>暂停下载：不再回 ack，发送端的窗口很快填满并停在原地。</summary>
    public void PauseIncoming(string transferId)
    {
        lock (sync)
        {
            if (incoming.TryGetValue(transferId, out var transfer))
            {
                transfer.Paused = true;
            }
        }
    }

    /// <summary>继续下载：补发一次 ack 把发送端叫醒。</summary>
    public void ResumeIncoming(string transferId)
    {
        lock (sync)
        {
            if (!incoming.TryGetValue(transferId, out var transfer) || !transfer.Paused)
            {
                return;
            }
            transfer.Paused = false;
            transfer.LastActivity = DateTimeOffset.UtcNow;
            if (transfer.LastChunkIndex >= 0)
            {
                Send("ack", transfer.TransferId, transfer.Origin, chunkIndex: transfer.LastChunkIndex);
            }
        }
    }

    /// <summary>取消下载：丢掉已写的半成品，并通知发送端停止。</summary>
    public void CancelIncoming(string transferId)
    {
        lock (sync)
        {
            if (incoming.Remove(transferId, out var transfer))
            {
                try
                {
                    transfer.Stream?.Dispose();
                }
                catch
                {
                    // 忽略：文件可能已被占用，删目录时一并失败。
                }
                transfer.Stream = null;
                try
                {
                    Directory.Delete(transfer.Directory, recursive: true);
                }
                catch
                {
                    // 忽略：残留目录由用户手动清理。
                }
                Send("cancel", transfer.TransferId, transfer.Origin, reason: "cancelled by user");
                StopWatchdogIfIdle();
            }
            pendingOffers.Remove(transferId);
        }
    }

    public void DeclineOffer(string transferId)
    {
        lock (sync)
        {
            if (pendingOffers.Remove(transferId, out var offer))
            {
                Send("cancel", offer.TransferId, offer.Origin, reason: "declined");
            }
            StopWatchdogIfIdle();
        }
    }

    private void StartIncoming(string transferId, string origin, List<FileTransferFileInfo> files, long totalBytes)
    {
        var directory = receiveRoot;
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch
        {
            Send("cancel", transferId, origin, reason: "cannot create destination");
            return;
        }

        // Sanitize names up front, de-duplicating collisions so two offered "a.txt" entries don't
        // silently stream into one file - and so a new transfer never overwrites one already on disk.
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sanitized = files.Select((file, index) =>
        {
            var name = SafeFileName(file.Name, $"clipboard-file-{index + 1}");
            var candidate = name;
            var counter = 2;
            while (seenNames.Contains(candidate) || File.Exists(Path.Combine(directory, candidate)))
            {
                var extension = Path.GetExtension(name);
                var stem = Path.GetFileNameWithoutExtension(name);
                candidate = $"{stem} ({counter++}){extension}";
            }
            seenNames.Add(candidate);
            return new FileTransferFileInfo { Name = candidate, Size = file.Size };
        }).ToList();

        var transfer = new IncomingTransfer
        {
            TransferId = transferId,
            Origin = origin,
            Directory = directory,
            Files = sanitized,
            TotalBytes = sanitized.Sum(f => f.Size)
        };
        incoming[transferId] = transfer;
        StartWatchdogIfNeeded();
        Send("accept", transfer.TransferId, transfer.Origin);
    }

    /// Receives a "chunk" decoded from a binary BulkFrame: the metadata message plus the raw bytes,
    /// which go straight to disk with no base64 decode.
    public void HandleChunk(FileTransferMessage message, byte[] data)
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }
            HandleChunkLocked(message, data);
        }
    }

    private void HandleChunkLocked(FileTransferMessage message, byte[] data)
    {
        if (!incoming.TryGetValue(message.TransferId, out var transfer) || transfer.Origin != message.Origin)
        {
            return;
        }

        if (message.ChunkIndex != transfer.ExpectedChunkIndex
            || message.FileIndex != transfer.FileIndex
            || transfer.FileIndex >= transfer.Files.Count
            || data.Length == 0
            || data.Length > ChunkBytes
            || transfer.BytesWrittenOfCurrentFile + data.Length > transfer.Files[transfer.FileIndex].Size)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: "protocol error");
            return;
        }

        try
        {
            transfer.Stream ??= OpenNextFile(transfer);
            transfer.Stream.Write(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: ex.Message);
            return;
        }

        transfer.Hasher.AppendData(data);
        transfer.BytesWrittenOfCurrentFile += data.Length;
        transfer.TotalBytesWritten += data.Length;
        transfer.ExpectedChunkIndex++;
        transfer.LastChunkIndex = message.ChunkIndex ?? transfer.LastChunkIndex;
        transfer.LastActivity = DateTimeOffset.UtcNow;
        if (!transfer.Paused)
        {
            Send("ack", transfer.TransferId, transfer.Origin, chunkIndex: transfer.LastChunkIndex);
        }
        ReportReceiveProgress(transfer);
    }

    private void HandleFileDone(FileTransferMessage message)
    {
        if (!incoming.TryGetValue(message.TransferId, out var transfer) || transfer.Origin != message.Origin)
        {
            return;
        }
        if (message.FileIndex != transfer.FileIndex || transfer.FileIndex >= transfer.Files.Count)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: "protocol error");
            return;
        }

        var file = transfer.Files[transfer.FileIndex];
        try
        {
            // A zero-byte file arrives as a bare fileDone with no preceding chunk; materialize it.
            transfer.Stream ??= OpenNextFile(transfer);
            transfer.Stream.Dispose();
            transfer.Stream = null;
        }
        catch (Exception ex)
        {
            AbortIncoming(transfer, notifyPeer: true, failure: ex.Message);
            return;
        }

        var digest = Convert.ToHexString(transfer.Hasher.GetHashAndReset()).ToLowerInvariant();
        if (transfer.BytesWrittenOfCurrentFile != file.Size
            || message.Sha256 is not { } expected
            || !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            AbortIncoming(transfer, notifyPeer: true, failure: "checksum mismatch");
            return;
        }

        transfer.FileIndex++;
        transfer.BytesWrittenOfCurrentFile = 0;
        transfer.LastActivity = DateTimeOffset.UtcNow;

        if (transfer.FileIndex == transfer.Files.Count)
        {
            incoming.Remove(transfer.TransferId);
            StopWatchdogIfIdle();
            Send("done", transfer.TransferId, transfer.Origin);
            TransferCompleted?.Invoke(transfer.TransferId, transfer.WrittenPaths, transfer.TotalBytes);
            FilesReceived?.Invoke(transfer.WrittenPaths, transfer.TotalBytes);
        }
    }

    private void HandleCancel(FileTransferMessage message)
    {
        if (incoming.TryGetValue(message.TransferId, out var incomingTransfer) && incomingTransfer.Origin == message.Origin)
        {
            AbortIncoming(incomingTransfer, notifyPeer: false, failure: message.Reason ?? "cancelled by sender");
        }
        // 还没被点接收的 offer 被发送端撤回：面板上这一行必须消失，否则点它什么也不会发生。
        if (pendingOffers.Remove(message.TransferId))
        {
            OfferWithdrawn?.Invoke(message.TransferId);
        }
        if (outgoing is { } outgoingTransfer && outgoingTransfer.TransferId == message.TransferId)
        {
            FinishOutgoing(outgoingTransfer, failure: message.Reason ?? "cancelled by receiver");
        }
    }

    private FileStream OpenNextFile(IncomingTransfer transfer)
    {
        var path = Path.Combine(transfer.Directory, transfer.Files[transfer.FileIndex].Name);
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        transfer.WrittenPaths.Add(path);
        return stream;
    }

    private void ReportReceiveProgress(IncomingTransfer transfer)
    {
        if (transfer.TotalBytes <= 0)
        {
            return;
        }
        var percent = (int)(transfer.TotalBytesWritten * 100 / transfer.TotalBytes);
        if (percent == transfer.LastReportedPercent)
        {
            return;
        }
        transfer.LastReportedPercent = percent;
        ReceiveProgress?.Invoke(transfer.TransferId, percent);
        StatusChanged?.Invoke(AppText.Format("status.fileReceiveProgress", percent));
    }

    private void AbortIncoming(IncomingTransfer transfer, bool notifyPeer, string? failure)
    {
        if (!incoming.Remove(transfer.TransferId))
        {
            return;
        }
        transfer.Stream?.Dispose();
        transfer.Stream = null;
        try
        {
            Directory.Delete(transfer.Directory, recursive: true);
        }
        catch
        {
            // Best effort; a stray partial directory is harmless.
        }
        if (notifyPeer)
        {
            Send("cancel", transfer.TransferId, transfer.Origin, reason: failure);
        }
        if (failure is not null)
        {
            StatusChanged?.Invoke(AppText.Format("status.fileTransferFailed", failure));
        }
        StopWatchdogIfIdle();
    }

    // MARK: Watchdog

    /// Transfers ride the same silent-drop transport as everything else, so a vanished peer (or a
    /// peer that never understood the offer) must be detected by inactivity rather than an error.
    private void StartWatchdogIfNeeded()
    {
        watchdog ??= new System.Threading.Timer(_ => CheckTimeouts(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void StopWatchdogIfIdle()
    {
        if (outgoing is not null || incoming.Count > 0)
        {
            return;
        }
        watchdog?.Dispose();
        watchdog = null;
    }

    private void CheckTimeouts()
    {
        lock (sync)
        {
            var cutoff = DateTimeOffset.UtcNow - InactivityTimeout;
            foreach (var offerId in pendingOffers.Values
                         .Where(o => DateTimeOffset.UtcNow - o.CreatedAt > OfferTimeout)
                         .Select(o => o.TransferId).ToList())
            {
                pendingOffers.Remove(offerId);
                OfferWithdrawn?.Invoke(offerId);
            }
            if (outgoing is { } unaccepted && !unaccepted.Accepted
                && DateTimeOffset.UtcNow - unaccepted.CreatedAt > OfferTimeout)
            {
                Send("cancel", unaccepted.TransferId, unaccepted.Target, reason: "not accepted in 30 minutes");
                FinishOutgoing(unaccepted, failure: "not accepted in 30 minutes");
            }
            else if (outgoing is { Accepted: true } transfer && transfer.LastActivity < cutoff)
            {
                // 只对"已被接受、之后停滞"的传输做 30 秒判死。
                // 还没被点接收的 offer 由上面的 30 分钟规则负责，不能被这里的 30 秒误杀。
                Send("cancel", transfer.TransferId, transfer.Target, reason: "timed out");
                FinishOutgoing(transfer, failure: "timed out");
            }
            foreach (var incomingTransfer in incoming.Values.Where(t => t.LastActivity < cutoff).ToList())
            {
                AbortIncoming(incomingTransfer, notifyPeer: true, failure: "timed out");
            }
        }
    }

    // MARK: Helpers

    private void Send(
        string kind,
        string transferId,
        string target,
        List<FileTransferFileInfo>? files = null,
        int? fileIndex = null,
        int? chunkIndex = null,
        string? dataBase64 = null,
        string? sha256 = null,
        string? reason = null)
    {
        MessageReady?.Invoke(new FileTransferMessage
        {
            Type = "file",
            Origin = deviceId,
            Target = target,
            Kind = kind,
            TransferId = transferId,
            Files = files,
            FileIndex = fileIndex,
            ChunkIndex = chunkIndex,
            DataBase64 = dataBase64,
            Sha256 = sha256,
            Reason = reason,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private static string SafeFileName(string? name, string fallback)
    {
        var fileName = Path.GetFileName(name ?? "");
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return fallback;
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(invalid, '_');
        }

        fileName = fileName.Trim();
        return string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ? fallback : fileName;
    }
}
