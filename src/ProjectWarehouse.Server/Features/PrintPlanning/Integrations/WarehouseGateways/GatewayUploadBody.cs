using System.Security.Cryptography;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.WarehouseGateways;

internal sealed record GatewayUploadBody(byte[] Prefix, byte[] Suffix, long FileLength, Func<Stream> OpenStream)
{
    public async Task<(FileStream Stream, string Sha256)> StageAsync(CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(path, options);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await AppendAsync(Prefix);
            await using var source = OpenStream();
            var buffer = new byte[64 * 1024];
            for (var remaining = FileLength; remaining > 0;)
            {
                var chunk = buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining));
                await source.ReadExactlyAsync(chunk, ct);
                await AppendAsync(chunk);
                remaining -= chunk.Length;
            }
            await AppendAsync(Suffix);
            stream.Position = 0;
            return (stream, Convert.ToHexStringLower(hash.GetHashAndReset()));

            async ValueTask AppendAsync(ReadOnlyMemory<byte> bytes)
            {
                hash.AppendData(bytes.Span);
                await stream.WriteAsync(bytes, ct);
            }
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }
}
