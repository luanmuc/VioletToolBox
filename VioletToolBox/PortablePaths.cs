using System;
using System.IO;

/// <summary>
/// 绿色版路径约定：所有运行期生成的临时文件、缓存、日志、备份和默认输出
/// 都放在程序所在目录的 Data 子目录（以及程序目录内既有的 tmp/bak 目录）下。
/// </summary>
internal static class PortablePaths
{
    public static string Root
    {
        get
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = AppContext.BaseDirectory;
            }

            return Path.GetFullPath(baseDir);
        }
    }

    public static string DataRoot => EnsureDirectory(Path.Combine(Root, "Data"));
    public static string TempRoot => EnsureDirectory(Path.Combine(DataRoot, "temp"));
    public static string LogRoot => EnsureDirectory(Path.Combine(DataRoot, "log"));
    public static string CacheRoot => EnsureDirectory(Path.Combine(DataRoot, "cache"));
    public static string OutputRoot => EnsureDirectory(Path.Combine(DataRoot, "output"));
    public static string DownloadRoot => EnsureDirectory(Path.Combine(DataRoot, "Download"));
    public static string BackupRoot => EnsureDirectory(Path.Combine(DataRoot, "Backup"));

    public static string EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }

    public static string NewTempFile(string extension = ".tmp")
    {
        return Path.Combine(TempRoot, "vt_" + Guid.NewGuid().ToString("N") + extension);
    }
}
