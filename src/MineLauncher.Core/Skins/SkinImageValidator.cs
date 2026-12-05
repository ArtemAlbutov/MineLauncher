namespace MineLauncher.Core.Skins;

/// <summary>
/// Checks a skin PNG by reading its IHDR header: only 64x64 and 64x32 are valid Minecraft skins.
/// Bytes are never trusted: a file that is not a PNG is rejected before any image decoding.
/// </summary>
public static class SkinImageValidator
{
    public const int MaxSizeBytes = 24 * 1024;

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static bool IsValid(byte[]? png, out int width, out int height, out string? error)
    {
        width = 0;
        height = 0;

        if (png is null || png.Length == 0)
        {
            error = "Файл пуст";
            return false;
        }

        if (png.Length > MaxSizeBytes)
        {
            error = $"Файл больше {MaxSizeBytes / 1024} КБ";
            return false;
        }

        // Signature (8) + IHDR length (4) + "IHDR" (4) + width (4) + height (4).
        if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            error = "Файл не является PNG";
            return false;
        }

        if (png[12] != 'I' || png[13] != 'H' || png[14] != 'D' || png[15] != 'R')
        {
            error = "Повреждённый PNG: нет заголовка IHDR";
            return false;
        }

        width = ReadBigEndianInt32(png, 16);
        height = ReadBigEndianInt32(png, 20);

        if (width != 64 || (height != 64 && height != 32))
        {
            error = $"Неподдерживаемый размер скина {width}×{height}, нужен 64×64 или 64×32";
            return false;
        }

        error = null;
        return true;
    }

    private static int ReadBigEndianInt32(byte[] buffer, int offset)
        => (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];
}
