using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace VelvetCast;

internal sealed record Settings(string ApplicationId = "", bool Enabled = true, bool Artwork = true,
    bool Browser = true, bool Russian = true)
{
    internal static readonly string? BundledId = typeof(Settings).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "DiscordApplicationId" && ValidId(attribute.Value))?.Value;
    internal string DiscordId => BundledId ?? ApplicationId;
    internal static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VelvetCast");
    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), Wire.Json) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        string pending = FilePath + ".tmp";
        File.WriteAllText(pending, JsonSerializer.Serialize(this, Wire.Json));
        File.Move(pending, FilePath, overwrite: true);
    }

    public static bool ValidId(string? id) => id is { Length: >= 17 and <= 20 } &&
        ulong.TryParse(id, System.Globalization.NumberStyles.None, null, out ulong value) && value > 0;
}

internal static class BrowserBridge
{
    internal const string Origin = "chrome-extension://gnhpfajoclcpghobmkcobgfgfboacnpb/";
    private const string HostName = "app.velvetcast.media";
    private const string PipeName = "VelvetCast.LocalMedia.v1";
    private const int Limit = 8192;

    public static void Register()
    {
        Directory.CreateDirectory(Settings.Folder);
        var file = Path.Combine(Settings.Folder, HostName + ".json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            name = HostName,
            description = "VelvetCast browser media bridge",
            path = Environment.ProcessPath,
            type = "stdio",
            allowed_origins = new[] { Origin }
        }, Wire.Json));
        foreach (var browser in new[] { @"Google\Chrome", @"Microsoft\Edge", @"Yandex\YandexBrowser",
                     @"Chromium", @"BraveSoftware\Brave-Browser", @"Vivaldi" })
        {
            using var entry = Registry.CurrentUser.CreateSubKey($@"Software\{browser}\NativeMessagingHosts\{HostName}");
            entry.SetValue("", file);
        }
    }

    public static async Task RunHostAsync()
    {
        using var input = Console.OpenStandardInput();
        while (true)
        {
            try
            {
                byte[] payload = await ReadAsync(input, CancellationToken.None).ConfigureAwait(false);
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                using var timeout = new CancellationTokenSource(400);
                try
                {
                    await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
                    var header = new byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
                    await client.WriteAsync(header, timeout.Token).ConfigureAwait(false);
                    await client.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
                    await client.FlushAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException
                    or UnauthorizedAccessException) { }
            }
            catch (IOException) { return; }
        }
    }

    public static async Task ListenAsync(BrowserMediaStore store, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(500);
                byte[] payload = await ReadAsync(server, timeout.Token).ConfigureAwait(false);
                var message = JsonSerializer.Deserialize<BrowserMessage>(payload, Wire.Json);
                if (message is not null) store.Update(message);
            }
            catch (IOException) when (stop.IsCancellationRequested) { return; }
            catch (IOException)
            {
                try { await Task.Delay(150, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            catch (Exception error) when (error is JsonException or OperationCanceledException) { }
        }
    }

    private static async Task<byte[]> ReadAsync(Stream input, CancellationToken token)
    {
        var header = new byte[4];
        await input.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > Limit) throw new IOException("Invalid browser frame length.");
        var payload = new byte[length];
        await input.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return payload;
    }
}
