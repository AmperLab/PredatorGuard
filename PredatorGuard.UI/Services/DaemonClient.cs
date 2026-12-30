using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PredatorGuard.Shared;

namespace PredatorGuard.UI.Services;

public sealed class IpcException(string message) : Exception(message);

/// <summary>Клиент канала к демону PredatorGuard (SYSTEM). Сам переподключается, если демон перезапустили.</summary>
public sealed class DaemonClient : IDisposable
{
    public event Action<string, JsonElement?>? EventReceived;
    public event Action<bool>? ConnectionChanged;

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcMessage>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private StreamWriter? _writer;
    private int _nextId;

    public bool IsConnected { get; private set; }

    public void Start() => _ = Task.Run(ConnectLoopAsync);

    private async Task ConnectLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(".", IpcNames.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2000, _cts.Token).ConfigureAwait(false);

                using var reader = new StreamReader(pipe, new UTF8Encoding(false));
                _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                IsConnected = true;
                ConnectionChanged?.Invoke(true);

                while (!_cts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (line is null)
                        break;
                    HandleLine(line);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // демон не запущен или канал закрыт — повторим позже
            }
            finally
            {
                bool wasConnected = IsConnected;
                IsConnected = false;
                _writer = null;
                FailPending();
                try { pipe?.Dispose(); } catch { /* ignore */ }
                if (wasConnected)
                    ConnectionChanged?.Invoke(false);
            }

            try { await Task.Delay(3000, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void HandleLine(string line)
    {
        IpcMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<IpcMessage>(line, IpcJson.Options);
        }
        catch (JsonException)
        {
            return;
        }
        if (message is null)
            return;

        if (message.Event is not null)
            EventReceived?.Invoke(message.Event, message.Data);
        else if (_pending.TryRemove(message.Id, out var tcs))
            tcs.TrySetResult(message);
    }

    private void FailPending()
    {
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var tcs))
                tcs.TrySetException(new IpcException("Связь с демоном потеряна."));
        }
    }

    public async Task<JsonElement?> RequestAsync(string cmd, object? data = null, int timeoutMs = 8000)
    {
        var writer = _writer ?? throw new IpcException("Демон не подключён.");
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            var request = new IpcRequest
            {
                Id = id,
                Cmd = cmd,
                Data = data is null ? null : JsonSerializer.SerializeToElement(data, IpcJson.Options),
            };
            string line = JsonSerializer.Serialize(request, IpcJson.Options);

            await _writeLock.WaitAsync().ConfigureAwait(false);
            try { await writer.WriteLineAsync(line).ConfigureAwait(false); }
            finally { _writeLock.Release(); }

            using var timeout = new CancellationTokenSource(timeoutMs);
            using var registration = timeout.Token.Register(() => tcs.TrySetCanceled());

            IpcMessage response;
            try
            {
                response = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new IpcException("Демон не ответил вовремя.");
            }

            if (!response.Ok)
                throw new IpcException(response.Error ?? "Ошибка демона.");
            return response.Data;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Отправить команду без ожидания ответа (для частых событий, например нажатий клавиш).</summary>
    public async Task NotifyAsync(string cmd, object? data = null)
    {
        var writer = _writer;
        if (writer is null)
            return;

        var request = new IpcRequest
        {
            Id = 0,
            Cmd = cmd,
            Data = data is null ? null : JsonSerializer.SerializeToElement(data, IpcJson.Options),
        };
        string line = JsonSerializer.Serialize(request, IpcJson.Options);

        try
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try { await writer.WriteLineAsync(line).ConfigureAwait(false); }
            finally { _writeLock.Release(); }
        }
        catch
        {
            // канал оборвался — переподключение сделает ConnectLoop
        }
    }

    public async Task<T> GetAsync<T>(string cmd, object? data = null) where T : class
    {
        JsonElement? element = await RequestAsync(cmd, data).ConfigureAwait(false);
        if (element is null)
            throw new IpcException("Пустой ответ демона.");
        return JsonSerializer.Deserialize<T>(element.Value.GetRawText(), IpcJson.Options)
               ?? throw new IpcException("Не удалось разобрать ответ демона.");
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
