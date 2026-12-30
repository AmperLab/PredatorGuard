using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PredatorGuard.Shared;

namespace PredatorGuard.Ipc;

/// <summary>
/// Именованный канал между демоном (SYSTEM) и приложением пользователя. Протокол: одна строка JSON = одно сообщение.
/// Запрос: {"id":1,"cmd":"getState","data":{…}}. Ответ: {"id":1,"ok":true,"data":{…}}.
/// Событие от демона: {"event":"profileChanged","data":{…}}.
/// Через канал доступны только безопасные команды (профили, подсветка, вентиляторы, настройки) — не произвольный доступ к железу.
/// </summary>
internal sealed class IpcServer : IDisposable
{
    private readonly Func<string, JsonElement?, object?> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Connection> _connections = new();
    private readonly object _lock = new();

    public IpcServer(Func<string, JsonElement?, object?> handler) => _handler = handler;

    public void Start() => Task.Run(AcceptLoopAsync);

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            IpcNames.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 64 * 1024,
            outBufferSize: 64 * 1024,
            pipeSecurity: security);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                var connection = new Connection(pipe, this);
                lock (_lock) _connections.Add(connection);
                _ = Task.Run(() => connection.RunAsync(_cts.Token));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                return;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                Log.Warn($"IPC: {ex.Message}");
                try { await Task.Delay(1000, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Разослать событие всем подключённым приложениям.</summary>
    public void Broadcast(string eventName, object? data)
    {
        string line = JsonSerializer.Serialize(new IpcMessage
        {
            Event = eventName,
            Ok = true,
            Data = data is null ? null : JsonSerializer.SerializeToElement(data, IpcJson.Options),
        }, IpcJson.Options);

        Connection[] snapshot;
        lock (_lock) snapshot = _connections.ToArray();

        foreach (var connection in snapshot)
            _ = connection.SendAsync(line);
    }

    private void Remove(Connection connection)
    {
        lock (_lock) _connections.Remove(connection);
    }

    public void Dispose()
    {
        _cts.Cancel();
        Connection[] snapshot;
        lock (_lock) snapshot = _connections.ToArray();
        foreach (var c in snapshot) c.Dispose();
        _cts.Dispose();
    }

    private sealed class Connection : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly IpcServer _owner;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public Connection(NamedPipeServerStream pipe, IpcServer owner)
        {
            _pipe = pipe;
            _owner = owner;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        }

        public async Task RunAsync(CancellationToken token)
        {
            try
            {
                using var reader = new StreamReader(_pipe, new UTF8Encoding(false));
                while (!token.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (line is null)
                        break;

                    // Не ждём завершения: медленная команда (например, чтение датчиков) не должна задерживать
                    // следующие, прежде всего нажатия клавиш для анимации.
                    _ = HandleAsync(line);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                Log.Warn($"IPC-клиент: {ex.Message}");
            }
            finally
            {
                _owner.Remove(this);
                Dispose();
            }
        }

        private async Task HandleAsync(string line)
        {
            IpcRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<IpcRequest>(line, IpcJson.Options);
            }
            catch (JsonException)
            {
                return;
            }
            if (request is null)
                return;

            bool isNotification = request.Id == 0;   // уведомление: ответ не нужен
            var response = new IpcMessage { Id = request.Id, Ok = true };
            try
            {
                object? data;
                if (request.Cmd == IpcCommands.KeyZone)
                    data = _owner._handler(request.Cmd, request.Data);          // быстрый путь без пула потоков
                else
                    data = await Task.Run(() => _owner._handler(request.Cmd, request.Data)).ConfigureAwait(false);

                if (data is not null)
                    response.Data = JsonSerializer.SerializeToElement(data, IpcJson.Options);
            }
            catch (Exception ex)
            {
                response.Ok = false;
                response.Error = ex.Message;
            }

            if (isNotification)
                return;

            await SendAsync(JsonSerializer.Serialize(response, IpcJson.Options)).ConfigureAwait(false);
        }

        public async Task SendAsync(string line)
        {
            try
            {
                await _writeLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _writer.WriteLineAsync(line).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
            catch
            {
                // клиент отключился — RunAsync закроет соединение
            }
        }

        public void Dispose()
        {
            try { _pipe.Dispose(); } catch { /* ignore */ }
        }
    }
}
