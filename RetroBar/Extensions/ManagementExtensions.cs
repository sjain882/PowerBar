using ManagedShell.Common.Logging;
using System;
using System.Collections.Generic;
using System.IO;

internal static class ManagementExtensions
{
    private const string AppDataFolderName = "PowerBar";
    private const string LegacyAppDataFolderName = "RetroBar";

    public static string InLocalAppData(this string path1, string path2 = "")
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppDataFolderName, path1, path2);
    }

    public static void MigrateFromRetroBarIfNeeded()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string powerBarDir = Path.Combine(localAppData, AppDataFolderName);
            string retroBarDir = Path.Combine(localAppData, LegacyAppDataFolderName);

            string targetSettings = Path.Combine(powerBarDir, "settings.json");
            if (File.Exists(targetSettings) || !Directory.Exists(retroBarDir))
            {
                return;
            }

            Directory.CreateDirectory(powerBarDir);

            string legacySettings = Path.Combine(retroBarDir, "settings.json");
            if (File.Exists(legacySettings))
            {
                File.Copy(legacySettings, targetSettings, overwrite: false);
            }

            CopyDirectoryIfMissing(Path.Combine(retroBarDir, "Themes"), Path.Combine(powerBarDir, "Themes"));
            CopyDirectoryIfMissing(Path.Combine(retroBarDir, "Languages"), Path.Combine(powerBarDir, "Languages"));
        }
        catch (Exception ex)
        {
            ShellLogger.Warning($"ManagementExtensions: Unable to migrate settings from RetroBar: {ex.Message}");
        }
    }

    private static void CopyDirectoryIfMissing(string sourceDir, string destDir)
    {
        if (!Directory.Exists(sourceDir))
        {
            return;
        }

        Directory.CreateDirectory(destDir);

        foreach (string sourceFile in Directory.GetFiles(sourceDir))
        {
            string destFile = Path.Combine(destDir, Path.GetFileName(sourceFile));
            if (!File.Exists(destFile))
            {
                File.Copy(sourceFile, destFile, overwrite: false);
            }
        }

        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryIfMissing(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }
    }

    public static void AddFrom(this List<string> list, string path, string extension, bool skipExisting = false)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string file in Directory.GetFiles(path, $"*.{extension}"))
        {
            string fileName = Path.GetFileNameWithoutExtension(file);
            if (skipExisting && list.Contains(fileName))
            {
                continue;
            }
            list.Add(fileName);
        }
    }
}