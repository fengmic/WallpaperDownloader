namespace WallpaperDownloader.Core.Security;

public static class Adler32
{
    private const uint Modulus = 65521;
    private const int MaximumBlockLength = 5552;

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint a = 0;
        uint b = 0;

        while (!data.IsEmpty)
        {
            var blockLength = Math.Min(data.Length, MaximumBlockLength);
            var block = data[..blockLength];
            var index = 0;
            while (index + 16 <= block.Length)
            {
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
                b += a += block[index++];
            }

            while (index < block.Length)
            {
                b += a += block[index++];
            }

            a %= Modulus;
            b %= Modulus;
            data = data[blockLength..];
        }

        return a | (b << 16);
    }
}
