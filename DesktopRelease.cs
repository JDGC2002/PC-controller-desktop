using System.Security.Cryptography;
using System.Text.Json;

internal sealed record DesktopRelease(Version Version, string? Notes, bool IsInstaller, long Size, string? Sha256)
{
    public string Number => Version.ToString(3);

    public static DesktopRelease Parse(JsonElement source)
    {
        var value = source.GetProperty("version").GetString();
        if (!Version.TryParse(value, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 ||
            parsed.ToString(3) != value) throw new JsonException("Invalid release version.");
        var version = new Version(parsed.Major, parsed.Minor, parsed.Build, 0);
        var installer = source.TryGetProperty("installer", out var flag) && flag.ValueKind == JsonValueKind.True;
        var size = source.GetProperty("size").GetInt64();
        var hash = source.GetProperty("sha256").GetString();
        if (size is < 1 or > 256L * 1024 * 1024 || hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new JsonException("Invalid release package.");
        return new(version, source.GetProperty("notes").GetString(), installer, size, hash);
    }

    public static async Task DownloadAsync(HttpClient client, Uri address, DesktopRelease release,
        string destination, CancellationToken cancellation)
    {
        if (!release.IsInstaller) throw new InvalidOperationException("The release is not an installer.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var partial = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = timeout.Token;
        try
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new IOException("Unexpected installer size.");
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var input = await response.Content.ReadAsStreamAsync(token);
            long downloaded = 0;
            var buffer = new byte[128 * 1024];
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    var count = await input.ReadAsync(buffer.AsMemory(), token);
                    if (count == 0) break;
                    downloaded += count;
                    if (downloaded > release.Size) throw new IOException("Installer exceeds the expected size.");
                    digest.AppendData(buffer, 0, count);
                    await file.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            if (downloaded != release.Size ||
                !Convert.ToHexString(digest.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Installer checksum mismatch.");
            File.Move(partial, destination, overwrite: true);
        }
        finally { File.Delete(partial); }
    }
}
