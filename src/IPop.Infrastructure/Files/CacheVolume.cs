using Microsoft.Extensions.Configuration;

namespace IPop.Infrastructure.Files;

/// The caches share the volume with uploads waiting for the NAS, recordings, news videos and the app releases, so
/// they stop writing while it has less than <c>Cache:MinFreeMb</c> (5120) free. What is cached already stays readable.
public static class CacheVolume
{
    public static long MinFreeBytes(IConfiguration config) => (config.GetValue<long?>("Cache:MinFreeMb") ?? 5120) * 1024 * 1024;

    /// False when writing <paramref name="bytes"/> into <paramref name="dir"/> (which must exist) would pass the limit.
    public static bool HasRoom(string dir, long bytes, long minFree)
    {
        try { return new DriveInfo(Path.GetFullPath(dir)).AvailableFreeSpace - bytes >= minFree; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }   // unknown: a failed write is handled anyway
    }
}
