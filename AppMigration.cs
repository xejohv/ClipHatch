using System;
using System.IO;

namespace ClipHatch;

/// <summary>
/// 1.3.0 起产品目录统一叫 ClipHatch；更早的 TailClip、上游的 ClipboardSync 都要搬到这里。
/// 搬家用 Move 而不是 Copy：两份 config.json 同时存在时没人说得清哪份在生效。
/// DeviceId 跟着一起搬，两端才不会被当成新设备重新配对。
/// </summary>
internal static class AppMigration
{
    private const string FolderName = "ClipHatch";

    /// <summary>由新到旧：TailClip 是 1.2 及更早的自有名，ClipboardSync 是上游遗留。</summary>
    private static readonly string[] LegacyFolderNames = ["TailClip", "ClipboardSync"];

    public static void RunOnce()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        MigrateFolder(appData, FolderName, LegacyFolderNames, rewriteConfig: true);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        MigrateFolder(localAppData, FolderName, ["TailClip"], rewriteConfig: false);
    }

    private static void MigrateFolder(string root, string folder, string[] legacyNames, bool rewriteConfig)
    {
        try
        {
            var current = Path.Combine(root, folder);

            // 新目录已存在就不动它：多半是已经迁过了，或者用户手动建过，合并反而危险。
            if (Directory.Exists(current))
            {
                return;
            }

            foreach (var legacyName in legacyNames)
            {
                var legacy = Path.Combine(root, legacyName);
                if (!Directory.Exists(legacy))
                {
                    continue;
                }

                Directory.Move(legacy, current);
                if (rewriteConfig)
                {
                    RewriteReceiveRoot(current, legacyName);
                }

                Diag.Write($"appdata migrated from {legacyName} to {folder} under {root}");
                return;
            }
        }
        catch
        {
            // 迁移失败不阻止启动：用户仍可手动在设置里把接收目录指回去。
        }
    }

    /// <summary>config.json 里存的是绝对路径，目录一搬家这个值就指向不存在的旧目录。</summary>
    private static void RewriteReceiveRoot(string current, string legacyName)
    {
        var configPath = Path.Combine(current, "config.json");
        if (!File.Exists(configPath))
        {
            return;
        }

        // JSON 里的分隔符是转义过的双反斜杠，所以只替换带转义的那一段。
        var text = File.ReadAllText(configPath);
        var replaced = text.Replace(legacyName + "\\\\", FolderName + "\\\\");
        if (!string.Equals(text, replaced, StringComparison.Ordinal))
        {
            File.WriteAllText(configPath, replaced);
        }
    }
}
