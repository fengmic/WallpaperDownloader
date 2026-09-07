namespace WallpaperDownloader.Core.Models;

internal static class ChunkRangeCodec
{
    internal const int MaxEncodedLength = 1_000_000;
    internal const int MaxChunkIndex = 1_000_000;
    internal const int MaxDecodedIndices = 500_000;

    public static string Encode(IEnumerable<int> indices)
    {
        var ordered = indices.Distinct().Order().ToArray();
        if (ordered.Length == 0)
        {
            return "";
        }

        var ranges = new List<string>();
        var start = ordered[0];
        var end = start;
        foreach (var index in ordered.Skip(1))
        {
            if (index == end + 1)
            {
                end = index;
                continue;
            }

            ranges.Add(start == end ? start.ToString() : $"{start}-{end}");
            start = end = index;
        }

        ranges.Add(start == end ? start.ToString() : $"{start}-{end}");
        return string.Join(',', ranges);
    }

    public static HashSet<int> Decode(string? value)
    {
        var result = new HashSet<int>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        if (value.Length > MaxEncodedLength)
        {
            throw new InvalidDataException("已完成分块记录超过安全长度限制。");
        }

        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('-');
            if (separator < 0)
            {
                if (int.TryParse(part, out var index) && index >= 0 && index <= MaxChunkIndex)
                {
                    result.Add(index);
                    EnsureDecodedCount(result.Count);
                }

                continue;
            }

            if (!int.TryParse(part[..separator], out var start) ||
                !int.TryParse(part[(separator + 1)..], out var end) ||
                start < 0 || end < start || end > MaxChunkIndex)
            {
                continue;
            }

            var rangeLength = (long)end - start + 1;
            if (rangeLength > MaxDecodedIndices || result.Count + rangeLength > MaxDecodedIndices)
            {
                throw new InvalidDataException("已完成分块记录超过安全数量限制。");
            }

            for (var index = start; index <= end; index++)
            {
                result.Add(index);
            }


            EnsureDecodedCount(result.Count);
        }

        return result;
    }

    private static void EnsureDecodedCount(int count)
    {
        if (count > MaxDecodedIndices)
        {
            throw new InvalidDataException("已完成分块记录超过安全数量限制。");
        }
    }
}
