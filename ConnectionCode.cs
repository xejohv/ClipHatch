using System;

namespace ClipHatch;

/// <summary>
/// 「连接信息」分享码：cliphatch://主机:端口?pwd=密码。
/// 服务端一键复制，客户端粘一下就能连上，省去手抄 IP、端口和密码。
/// </summary>
internal static class ConnectionCode
{
    public const string Prefix = "cliphatch://";

    /// <summary>1.2 及更早版本导出的分享码是这个前缀，改名后仍要认得。</summary>
    public const string LegacyPrefix = "tailclip://";
    public const int DefaultPort = 8787;

    public static string Encode(string? host, int port, string? password)
    {
        var clean = (host ?? "").Trim();
        if (clean.Length == 0 || port is <= 0 or > 65535)
        {
            return "";
        }

        return $"{Prefix}{clean}:{port}?pwd={Uri.EscapeDataString(password ?? "")}";
    }

    /// <summary>容错解析：分享码、裸 "主机:端口 密码"、多行粘贴都认。</summary>
    public static bool TryParse(string? text, out string host, out int port, out string password)
    {
        host = "";
        port = DefaultPort;
        password = "";

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var raw = text.Replace("\r", " ").Replace("\n", " ").Trim();
        var prefixLength = Prefix.Length;
        var scheme = raw.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (scheme < 0)
        {
            scheme = raw.IndexOf(LegacyPrefix, StringComparison.OrdinalIgnoreCase);
            prefixLength = LegacyPrefix.Length;
        }

        if (scheme >= 0)
        {
            raw = raw[(scheme + prefixLength)..].Trim();
        }

        var query = "";
        var questionMark = raw.IndexOf('?');
        if (questionMark >= 0)
        {
            query = raw[(questionMark + 1)..];
            raw = raw[..questionMark];
        }

        raw = raw.Trim().TrimEnd('。', '.', ',', '，', ';', '；');
        if (raw.Length == 0)
        {
            return false;
        }

        var parts = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var address = parts[0];
        if (password.Length == 0 && parts.Length > 1)
        {
            password = parts[1];
        }

        if (!TrySplitAddress(address, out host, out port))
        {
            return false;
        }

        if (query.Length > 0)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = pair[..separator].Trim().ToLowerInvariant();
                var value = pair[(separator + 1)..];
                if (key is "pwd" or "password" or "pass" or "key")
                {
                    password = Uri.UnescapeDataString(value);
                }
            }
        }

        return host.Length > 0;
    }

    private static bool TrySplitAddress(string address, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        address = address.Trim().Trim('/', ',');

        if (address.StartsWith('['))
        {
            var close = address.IndexOf(']');
            if (close > 0)
            {
                host = address[1..close];
                var rest = address[(close + 1)..].TrimStart(':');
                if (int.TryParse(rest, out var parsedV6))
                {
                    port = parsedV6;
                }

                return host.Length > 0;
            }

            return false;
        }

        var colon = address.LastIndexOf(':');
        if (colon > 0 && int.TryParse(address[(colon + 1)..], out var parsedPort))
        {
            host = address[..colon].Trim();
            port = parsedPort is > 0 and <= 65535 ? parsedPort : DefaultPort;
            return host.Length > 0;
        }

        host = address;
        return host.Length > 0;
    }
}
