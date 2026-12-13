namespace Screenception.Core;

/// <summary>极简文件日志（同时写 stdout，便于重定向时抓取）。</summary>
public sealed class Log : IDisposable
{
    private readonly object _lock = new();
    private readonly StreamWriter? _writer;

    public string Path { get; }

    public Log(string path)
    {
        Path = path;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            _writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                AutoFlush = true,
            };
        }
        catch
        {
            _writer = null;
        }
    }

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}";
        lock (_lock)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
                // WinExe 且没有控制台时忽略
            }

            try
            {
                _writer?.WriteLine(line);
            }
            catch
            {
                // 日志写失败不影响主流程
            }
        }
    }

    public void Dispose() => _writer?.Dispose();
}
