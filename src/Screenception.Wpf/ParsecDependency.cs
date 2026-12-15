using System.Diagnostics;
using System.IO;
using Screenception.Core;

namespace Screenception.Desktop;

public static class ParsecDependency
{
    /// <summary>确保 Parsec VDD 可用：未安装时尝试用随包安装器静默安装。</summary>
    public static bool Ensure(Log log, Action<string>? status = null)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var vdd = ParsecVdd.TryOpen();
            if (vdd is not null)
            {
                vdd.Dispose();
                return true;
            }

            if (attempt == 0)
            {
                status?.Invoke("Installing Parsec Virtual Display Driver…");
                if (!TryRunInstaller(log)) break;
            }

            status?.Invoke("Waiting for the display driver…");
            Thread.Sleep(3000);
        }

        return ParsecVdd.TryOpen() is not null;
    }

    /// <summary>把目标尺寸写入 Parsec VDD 的槽 0（只用一个槽）。</summary>
    public static bool WriteCustomResolution(int width, int height, int hz, Log log)
    {
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(@"SOFTWARE\Parsec\vdd\0", true);
            if (key is null) return false;
            key.SetValue("width", width, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("height", height, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("hz", hz, Microsoft.Win32.RegistryValueKind.DWord);
            // 清空槽 1..4：避免历史/第三方旧自定义模式（尤其大分辨率）继续被驱动/系统保留
            for (var slot = 1; slot <= 4; slot++)
            {
                using var s = baseKey.CreateSubKey($@"SOFTWARE\Parsec\vdd\{slot}", true);
                if (s is null) continue;
                s.SetValue("width", 0, Microsoft.Win32.RegistryValueKind.DWord);
                s.SetValue("height", 0, Microsoft.Win32.RegistryValueKind.DWord);
                s.SetValue("hz", 0, Microsoft.Win32.RegistryValueKind.DWord);
            }
            log.Info($"custom resolution slot0 written: {width}x{height}@{hz}; slots 1-4 cleared");
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"write custom resolution failed: {ex.Message}");
            return false;
        }
    }

    private static bool TryRunInstaller(Log log)
    {
        var installer = Path.Combine(AppContext.BaseDirectory, "tools", "vdd", "parsec", "parsec-vdd-0.45.0.0.exe");
        if (!File.Exists(installer))
        {
            log.Warn($"Parsec VDD installer not found at {installer}");
            return false;
        }

        try
        {
            log.Info($"running Parsec VDD installer: {installer}");
            // NSIS 安装器：/S 静默；进程已提权，不再使用 runas（避免第二次 UAC）
            var psi = new ProcessStartInfo(installer, "/S")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(psi);
            process?.WaitForExit(120000);
            log.Info($"installer exit code: {process?.ExitCode}");
            Thread.Sleep(5000);
            return true;
        }
        catch (Exception ex)
        {
            log.Warn($"installer failed: {ex.Message}");
            return false;
        }
    }
}






