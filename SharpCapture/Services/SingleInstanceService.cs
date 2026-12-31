using System.IO;
using System.IO.Pipes;
using System.Text;

namespace SharpCapture.Services;

/// <summary>
/// 单实例命令转发（P0-8 / P0-9）：第二个实例通过命名管道把启动参数发给已运行实例，
/// 由已运行实例唤起主窗或执行截图动作，而不是只弹「已在运行」然后退出。
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    private readonly string _pipeName;
    private Thread? _serverThread;
    private volatile bool _disposed;
    private NamedPipeServerStream? _server;

    /// <summary>收到第二个实例的命令（参数原样，如 "capture" / "translate"）</summary>
    public event Action<string>? CommandReceived;

    public SingleInstanceService(string appKey = "SharpCapture")
    {
        _pipeName = appKey + "_commands";
    }

    /// <summary>在第一个实例内启动监听（后台线程）</summary>
    public void StartListener()
    {
        if (_serverThread != null) return;
        _serverThread = new Thread(ServerLoop)
        {
            IsBackground = true,
            Name = "SharpCapture.PipeListener"
        };
        _serverThread.Start();
    }

    private void ServerLoop()
    {
        while (!_disposed)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                _server = server;
                server.WaitForConnection();

                using var reader = new StreamReader(server, Encoding.UTF8);
                var line = reader.ReadLine();
                if (!string.IsNullOrWhiteSpace(line))
                    CommandReceived?.Invoke(line.Trim());
            }
            catch
            {
                if (_disposed) return;
                Thread.Sleep(150);
            }
            finally
            {
                _server = null;
            }
        }
    }

    /// <summary>第二个实例调用：把命令发给已运行实例；发不出去返回 false</summary>
    public bool TrySend(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.Out, PipeOptions.None);
            client.Connect(400);
            using var writer = new StreamWriter(client, new UTF8Encoding(false));
            writer.WriteLine(command ?? string.Empty);
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _server?.Dispose(); } catch { /* 忽略 */ }
        try { _serverThread?.Join(300); } catch { /* 忽略 */ }
        _serverThread = null;
    }
}
