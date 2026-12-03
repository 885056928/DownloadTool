using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace DownloadTool.Services;

internal static class WindowsDownloadActions
{
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupEntry = "DownloadTool";

    public static string? ReadStartupCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupKey);
        return key?.GetValue(StartupEntry, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public static string GetStartupCommand()
    {
        string? executable = Environment.ProcessPath;
        if (executable is null || string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("无法定位客户端程序，请使用 DownloadTool.exe 启动后重试。");
        }

        // Run 项解析的是命令行，必须用引号包住路径，才能从含空格的目录正确启动。
        string command = $"\"{executable}\"";
        if (command.Length > 260)
        {
            throw new IOException("客户端路径过长，请移到较短的路径后重试。");
        }
        return command;
    }

    public static void WriteStartupCommand(string? command)
    {
        using var key = command is null ? Registry.CurrentUser.OpenSubKey(StartupKey, writable: true)
            : Registry.CurrentUser.CreateSubKey(StartupKey);
        if (command is null)
        {
            key?.DeleteValue(StartupEntry, throwOnMissingValue: false);
        }
        else
        {
            (key ?? throw new IOException("无法打开当前用户的自启动注册表项。")).SetValue(StartupEntry, command,
                RegistryValueKind.String);
        }
    }

    public static async Task RequestShutdownAsync()
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
        {
            // 正数超时会隐含强制关闭，倒计时由应用负责，让 Windows 正常关闭其他程序。
            Arguments = "/s /t 0",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(start) ?? throw new IOException("无法启动 Windows 关机程序。");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new IOException($"Windows 拒绝了关机请求（退出码 {process.ExitCode}）。");
        }
    }
}
