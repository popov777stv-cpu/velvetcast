using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VelvetCast;

internal sealed class Discord : IDisposable
{
    private NamedPipeClientStream? pipe;
    private string? applicationId;
    private Activity? last;
    private DateTimeOffset lastSent;
    private DateTimeOffset retryAfter;
    private bool sent;

    private sealed record Activity(int Type, string Details, string State, long Start, string? Image, string Source);

    public async Task<bool> UpdateAsync(string id, NowPlaying? media, bool artwork)
    {
        if (applicationId != id)
        {
            await ClearAsync();
            Disconnect();
            retryAfter = default;
            applicationId = id;
        }
        if (!Settings.ValidId(id)) return false;
        if (media is null)
        {
            if (last is not null) await ClearAsync();
            return pipe?.IsConnected == true;
        }
        var now = DateTimeOffset.UtcNow;
        var position = Math.Clamp(double.IsFinite(media.Position) ? media.Position : 0, 0, 31_536_000);
        var image = artwork ? media.Artwork ??
            $"https://raw.githubusercontent.com/popov777stv-cpu/velvetcast/v0.1.0/assets/menu/{(media.Video ? "video" : "radio")}.png" : null;
        var activity = new Activity(media.Video ? 3 : 2, Fit(media.Title),
            Fit(string.IsNullOrWhiteSpace(media.Artist) ? media.Source : media.Artist),
            now.AddSeconds(-position).ToUnixTimeSeconds(), image, Fit(media.Source));
        if (pipe?.IsConnected == true && sent && (now - lastSent < TimeSpan.FromSeconds(4) ||
            (now - lastSent < TimeSpan.FromSeconds(30) && last is { } old &&
                Math.Abs(old.Start - activity.Start) <= 3 && old with { Start = activity.Start } == activity)))
            return true;
        if (now < retryAfter) return false;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (pipe?.IsConnected != true) await ConnectAsync(id, limit.Token);
            await SetActivityAsync(new
            {
                type = activity.Type,
                details = activity.Details,
                state = activity.State,
                timestamps = new { start = activity.Start },
                assets = activity.Image is null ? null : new { large_image = activity.Image, large_text = activity.Source }
            }, limit.Token);
            last = activity;
            sent = true;
            lastSent = now;
            return true;
        }
        catch (Exception error) when (ProtocolError(error))
        {
            Disconnect();
            retryAfter = now.AddSeconds(5);
            return false;
        }
    }

    private async Task ConnectAsync(string id, CancellationToken token)
    {
        Disconnect();
        for (int index = 0; index < 10; index++)
        {
            var candidate = new NamedPipeClientStream(".", $"discord-ipc-{index}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await candidate.ConnectAsync(100, token);
                pipe = candidate;
                break;
            }
            catch (TimeoutException) { candidate.Dispose(); }
            catch { candidate.Dispose(); throw; }
        }
        if (pipe is null) throw new IOException("Discord desktop IPC could not be found.");
        await SendAsync(0, new { v = 1, client_id = id }, token);
        await WaitForAsync(root => root.TryGetProperty("evt", out var eventName) && eventName.GetString() == "READY", token);
    }

    private async Task ClearAsync()
    {
        try
        {
            if (pipe?.IsConnected == true && last is not null)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await SetActivityAsync(null, limit.Token);
                last = null;
                sent = false;
            }
        }
        catch (Exception error) when (ProtocolError(error)) { Disconnect(); }
    }

    public async Task CloseAsync()
    {
        await ClearAsync();
        Disconnect();
    }

    private async Task SetActivityAsync(object? activity, CancellationToken token)
    {
        var nonce = Guid.NewGuid().ToString("N");
        await SendAsync(1, new { cmd = "SET_ACTIVITY", args = new { pid = Environment.ProcessId, activity }, nonce }, token);
        await WaitForAsync(root => root.TryGetProperty("nonce", out var value) && value.GetString() == nonce, token);
    }

    private async Task WaitForAsync(Func<JsonElement, bool> matches, CancellationToken token)
    {
        var header = new byte[8];
        while (true)
        {
            await pipe!.ReadExactlyAsync(header, token);
            int operation = BinaryPrimitives.ReadInt32LittleEndian(header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (size is < 0 or > 1_048_576) throw new IOException("Invalid Discord frame size.");
            var payload = new byte[size];
            await pipe.ReadExactlyAsync(payload, token);
            if (operation == 2) throw new IOException("Discord closed the IPC connection.");
            if (operation == 3)
            {
                await WriteAsync(4, payload, token);
                continue;
            }
            if (operation != 1) continue;
            using var message = JsonDocument.Parse(payload);
            var root = message.RootElement;
            if (!matches(root)) continue;
            if (root.TryGetProperty("evt", out var eventName) && eventName.GetString() == "ERROR")
                throw new IOException("Discord rejected the Rich Presence update.");
            return;
        }
    }

    private Task SendAsync(int opcode, object data, CancellationToken token) =>
        WriteAsync(opcode, JsonSerializer.SerializeToUtf8Bytes(data, Wire.Json), token);

    private async Task WriteAsync(int opcode, byte[] payload, CancellationToken token)
    {
        var frame = new byte[payload.Length + 8];
        BinaryPrimitives.WriteInt32LittleEndian(frame, opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, 8);
        await pipe!.WriteAsync(frame, token);
        await pipe.FlushAsync(token);
    }

    private static string Fit(string value)
    {
        value = value.Trim();
        if (value.Length <= 128) return value.Length == 1 ? value + " " : value;
        return value[..(char.IsHighSurrogate(value[127]) ? 127 : 128)];
    }

    private static bool ProtocolError(Exception error) => error is IOException or TimeoutException
        or OperationCanceledException or JsonException or InvalidOperationException or UnauthorizedAccessException;

    private void Disconnect()
    {
        pipe?.Dispose();
        pipe = null;
        last = null;
        sent = false;
    }

    public void Dispose() => Disconnect();
}
