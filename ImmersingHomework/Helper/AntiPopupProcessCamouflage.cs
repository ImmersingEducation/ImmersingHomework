using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using ImmersingHomework.Enums;
using ImmersingHomework.Models;
using Serilog;

namespace ImmersingHomework.Helper;

/// <summary>
/// 反弹窗拦截「强力」档：用随机文件名的副本进程重新拉起自身，让任务管理器 / 进程枚举
/// 看到的进程名不再是本软件的名字。
/// </summary>
/// <remarks>
/// <para>
/// 本轮实现与原项目保持一致，只在应用所在目录复制可执行文件本身：
/// .NET 的 apphost 在构建时就把托管入口 DLL 的名字嵌进去了，因此把
/// <c>ImmersingHomework.exe</c> 复制成 <c>随机名.exe</c> 后再启动，仍会从同目录加载
/// <c>ImmersingHomework.dll</c> 和依赖，不需要复制整个目录。
/// </para>
/// <para>
/// 该步骤必须在 Avalonia 启动前完成，并且要在单实例锁释放后启动副本，否则副本会被
/// 误判成“已有实例”。副本进程会继承环境变量，因此用环境变量标记“已经是副本”，
/// 同时把副本路径记录到设置里，下次启动时清理旧副本。
/// </para>
/// <para>
/// 目录不可写（例如安装在 Program Files）或复制失败时会放弃进程名伪装并记录日志，
/// 已经生效的标题 / 截屏保护不受影响。
/// </para>
/// </remarks>
public static class AntiPopupProcessCamouflage
{
    /// <summary>标记当前进程已经是由强力档复制出来的副本。</summary>
    public const string GhostEnvironmentVariable = "IMMERSINGHOMEWORK_ANTI_POPUP_GHOST";

    private const string GhostEnvironmentValue = "1";

    private static readonly ILogger Logger = Log.ForContext(typeof(AntiPopupProcessCamouflage));

    /// <summary>
    /// 在 Avalonia 启动前调用。返回 <c>true</c> 表示已成功拉起重启副本，当前进程应尽快退出。
    /// </summary>
    /// <param name="args">原样传给副本的命令行参数。</param>
    /// <param name="releaseSingleInstanceLock">启动副本前释放当前进程持有的单实例锁。</param>
    /// <param name="reacquireSingleInstanceLock">副本启动失败时重新尝试取得单实例锁。</param>
    public static bool TryRelaunch(string[] args, Action releaseSingleInstanceLock,
        Func<bool> reacquireSingleInstanceLock)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var settings = AppSettings.Instance;
        var level = settings.AntiPopupLevel.Value;

        // 关闭 / 基础 / 进阶档：确保没有残留副本，然后按普通进程启动。
        if (level != AntiPopupLevel.Maximum)
        {
            CleanupStaleGhost();

            var currentPathForCleanup = Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentPathForCleanup) || !IsGhostProcess(currentPathForCleanup))
                settings.AntiPopupGhostSourceExePath.Value = null;

            return false;
        }

        var currentPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentPath) || !File.Exists(currentPath))
        {
            Logger.Warning("反弹窗拦截：无法确定当前可执行文件路径，跳过进程名伪装");
            return false;
        }

        // 已经是副本：把自己记录为待清理，不再继续复制，避免无限套娃。
        if (IsGhostProcess(currentPath))
        {
            CleanupStaleGhost();
            settings.LastAntiPopupGhostExePath.Value = currentPath;
            Logger.Debug("反弹窗拦截：当前已是随机进程名副本，跳过再次复制");
            return false;
        }

        if (Debugger.IsAttached)
        {
            Logger.Debug("反弹窗拦截：调试器已附加，跳过进程名伪装");
            return false;
        }

        // 只有 Windows 的 apphost 才有 .exe；其他入口（如 dotnet run）不具备复制条件。
        if (!string.Equals(Path.GetExtension(currentPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Warning("反弹窗拦截：当前入口不是 .exe，跳过进程名伪装: {Path}", currentPath);
            return false;
        }

        string ghostPath;
        try
        {
            var directory = Path.GetDirectoryName(currentPath);
            if (string.IsNullOrEmpty(directory))
                throw new IOException("无法确定应用目录");

            ghostPath = CreateGhostCopy(currentPath, directory);
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "反弹窗拦截：复制随机进程名副本失败，继续使用原进程");
            return false;
        }

        settings.LastAntiPopupGhostExePath.Value = ghostPath;
        settings.AntiPopupGhostSourceExePath.Value = currentPath;
        settings.Save();

        // 副本必须能在没有旧实例占着锁的情况下启动。
        releaseSingleInstanceLock();

        try
        {
            var startInfo = new ProcessStartInfo(ghostPath)
            {
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.Environment[GhostEnvironmentVariable] = GhostEnvironmentValue;
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo);
            if (process is null)
                throw new InvalidOperationException("Process.Start 返回 null");

            Logger.Information("反弹窗拦截：已以随机进程名启动副本: {GhostPath}", ghostPath);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "反弹窗拦截：启动随机进程名副本失败，回退到原进程");

            // 副本没能启动，必须把锁抢回来，否则当前进程会在没有单实例保护的情况下继续运行。
            if (!reacquireSingleInstanceLock())
                Logger.Error("反弹窗拦截：重新获取单实例锁失败");

            TryDelete(ghostPath);
            settings.LastAntiPopupGhostExePath.Value = null;
            return false;
        }
    }

    /// <summary>
    /// 从副本内部重启时优先回到原始可执行文件，避免切回低档位后进程名仍是随机的。
    /// 由 Launcher 启动时不走这里，交给 Launcher 继续处理待应用的更新。
    /// </summary>
    public static string? ResolveRestartEntryPoint(string? fallback)
    {
        if (!OperatingSystem.IsWindows())
            return fallback;

        var currentPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentPath) || !IsGhostProcess(currentPath))
            return fallback;

        var sourcePath = AppSettings.Instance.AntiPopupGhostSourceExePath.Value;
        return !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath)
            ? sourcePath
            : fallback;
    }

    /// <summary>
    /// 判断当前进程是否已经是「强力」档的副本：优先看环境变量，
    /// 环境变量在重启 / 外部启动时可能丢失，因此再用设置里记录的副本路径兜底。
    /// </summary>
    private static bool IsGhostProcess(string currentPath)
    {
        if (Environment.GetEnvironmentVariable(GhostEnvironmentVariable) == GhostEnvironmentValue)
            return true;

        var lastPath = AppSettings.Instance.LastAntiPopupGhostExePath.Value;
        return !string.IsNullOrWhiteSpace(lastPath) && PathsEqual(lastPath, currentPath);
    }

    /// <summary>删除上一次运行留下的副本；当前正在运行的副本本身不删除。</summary>
    private static void CleanupStaleGhost()
    {
        var settings = AppSettings.Instance;
        var lastPath = settings.LastAntiPopupGhostExePath.Value;
        if (string.IsNullOrWhiteSpace(lastPath))
            return;

        var currentPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(currentPath) && PathsEqual(lastPath, currentPath))
            return;

        if (TryDelete(lastPath))
        {
            Logger.Information("反弹窗拦截：已清理上次的随机进程名副本: {Path}", lastPath);
            settings.LastAntiPopupGhostExePath.Value = null;
        }
        // 删除失败通常是因为副本仍在退出中；保留记录，下次启动再清理。
    }

    private static string CreateGhostCopy(string sourcePath, string directory)
    {
        // 8~32 位随机串；这里取 16 位小写字母 + 数字，避免文件名本身带有可识别前缀。
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var fileName = RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 16) + ".exe";
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path))
                continue;

            File.Copy(sourcePath, path);

            if (!OperatingSystem.IsWindows())
            {
                // Windows 专属功能，这里只是保证代码被跨平台编译时行为也正确。
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            return path;
        }

        throw new IOException("无法生成不重复的随机文件名");
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            // 正在运行的副本在 Windows 上删除会失败，留给下次启动再清理即可。
            Logger.Debug(ex, "反弹窗拦截：清理副本文件失败: {Path}", path);
            return false;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
