using ZstdSharp;

namespace StrongholdLauncher.Core.Compression;

public static class ZstdHelper
{
    public static async Task CompressFileAsync(string sourcePath, string destPath, int level = 6, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        var tmp = destPath + ".tmp";
        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            await using (var zstd = new CompressionStream(dst, level))
            {
                await src.CopyToAsync(zstd, 128 * 1024, ct).ConfigureAwait(false);
            }
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
    }

    public static async Task DecompressFileAsync(string compressedPath, string destPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        var tmp = destPath + ".extract.tmp";
        try
        {
            await using (var src = new FileStream(compressedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            await using (var zstd = new DecompressionStream(src))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                await zstd.CopyToAsync(dst, 128 * 1024, ct).ConfigureAwait(false);
            }
            File.Move(tmp, destPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
    }
}
