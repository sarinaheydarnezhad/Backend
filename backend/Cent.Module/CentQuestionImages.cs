using System.Buffers.Binary;

namespace Cent.Module;

public sealed record QuestionImageInput(string? DataUrl);

internal static class CentQuestionImages
{
    internal const int MaxBytes = 1024 * 1024;
    private const string PngPrefix = "data:image/png;base64,";
    private const string JpegPrefix = "data:image/jpeg;base64,";
    private const string InvalidImage = "تصویر سؤال باید PNG یا JPEG معتبر با حجم حداکثر ۱ مگابایت باشد.";

    internal static string? Apply(string? current, QuestionImageInput? change)
    {
        if (change is null) return current;
        if (change.DataUrl is not { } dataUrl) return null;
        var prefix = dataUrl.StartsWith(PngPrefix, StringComparison.Ordinal) ? PngPrefix : JpegPrefix;
        CentModule.Check(dataUrl.StartsWith(prefix, StringComparison.Ordinal) &&
            dataUrl.Length - prefix.Length <= (MaxBytes + 2) / 3 * 4, InvalidImage);
        var bytes = new byte[(dataUrl.Length - prefix.Length) / 4 * 3];
        CentModule.Check(Convert.TryFromBase64Chars(dataUrl.AsSpan(prefix.Length), bytes, out var length), InvalidImage);
        var encoded = Encode(bytes.AsSpan(0, length));
        CentModule.Check(encoded.StartsWith(prefix, StringComparison.Ordinal), InvalidImage);
        return encoded;
    }

    internal static string Encode(ReadOnlySpan<byte> bytes)
    {
        CentModule.Check(bytes.Length is > 0 and <= MaxBytes, InvalidImage);
        var isPng = bytes.Length >= 45 &&
            bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            bytes[8..16].SequenceEqual(new byte[] { 0, 0, 0, 13, 73, 72, 68, 82 }) &&
            Fits(BinaryPrimitives.ReadUInt32BigEndian(bytes[16..20]), BinaryPrimitives.ReadUInt32BigEndian(bytes[20..24])) &&
            bytes.IndexOf("IDAT"u8) >= 0 &&
            bytes[^12..].SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 });
        var isJpeg = !isPng && IsJpeg(bytes);
        CentModule.Check(isPng || isJpeg, InvalidImage);
        return (isPng ? PngPrefix : JpegPrefix) + Convert.ToBase64String(bytes);
    }

    private static bool Fits(uint width, uint height) =>
        width is > 0 and <= 8192 && height is > 0 and <= 8192 && width * height <= 16_000_000;

    private static bool IsJpeg(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16 || bytes[0] != 0xff || bytes[1] != 0xd8 || bytes[^2] != 0xff || bytes[^1] != 0xd9)
            return false;
        var hasFrame = false;
        var offset = 2;
        while (offset + 3 < bytes.Length && bytes[offset++] == 0xff) {
            while (offset < bytes.Length && bytes[offset] == 0xff) offset++;
            if (offset + 2 >= bytes.Length) return false;
            var marker = bytes[offset++];
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[offset..]);
            if (length < 2 || length > bytes.Length - offset) return false;
            if (marker == 0xda) return hasFrame && length >= 6 && offset + length < bytes.Length - 2;
            if (marker is 0xc0 or 0xc1 or 0xc2) {
                if (length < 8 || !Fits(BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + 3)..]))) return false;
                hasFrame = true;
            }
            offset += length;
        }
        return false;
    }
}
