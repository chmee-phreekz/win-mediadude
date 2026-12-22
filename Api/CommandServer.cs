using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayerRegie.Models;

namespace MediaPlayerRegie.Api;

/// <summary>
/// Einfacher TCP-Textserver für Bitfocus Companion (Generic TCP). Befehle zeilenweise (Abschluss CR, LF oder CRLF;
/// ohne Abschluss wird nach kurzer Pause trotzdem ausgeführt). Antwort je Befehl: eine Zeile "OK ..." oder "ERR ...".
/// </summary>
internal sealed class CommandServer : IDisposable
{
    private readonly int _port;
    private readonly Func<string, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;

    public int Port => _port;

    public CommandServer(int port, Func<string, Task<string>> handler)
    {
        _port = port;
        _handler = handler;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        var l = _listener!;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => ClientLoop(client));
        }
    }

    private async Task ClientLoop(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var buf = new byte[1024];
                var sb = new StringBuilder();

                while (!_cts.IsCancellationRequested)
                {
                    int n;
                    if (sb.Length == 0)
                    {
                        n = await stream.ReadAsync(buf, 0, buf.Length, _cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // Rest ohne Zeilenende: kurz auf weitere Daten warten, sonst ausführen
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        idle.CancelAfter(200);
                        try { n = await stream.ReadAsync(buf, 0, buf.Length, idle.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                        {
                            await Run(sb.ToString(), stream).ConfigureAwait(false);
                            sb.Clear();
                            continue;
                        }
                    }
                    if (n <= 0) break;

                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                    int idx;
                    while ((idx = sb.ToString().IndexOfAny(new[] { '\r', '\n', '\0' })) >= 0)
                    {
                        var line = sb.ToString(0, idx);
                        sb.Remove(0, idx + 1);
                        await Run(line, stream).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppPaths.Log("API-Client: " + ex.Message);
            }
        }
    }

    private async Task Run(string line, NetworkStream stream)
    {
        line = line.Trim();
        if (line.Length == 0) return;
        string reply;
        try { reply = await _handler(line).ConfigureAwait(false); }
        catch (Exception ex) { AppPaths.Log("API-Befehl '" + line + "': " + ex); reply = "ERR " + ex.Message; }
        var bytes = Encoding.UTF8.GetBytes(reply + "\r\n");
        await stream.WriteAsync(bytes, 0, bytes.Length, _cts.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
    }
}
