using System.Globalization;

namespace Evariops.Formats.SimdJson.CompressedNdjson;

/// <summary>
/// The demo's query: how many records, how many are active, and the sum of the scores of the active records whose
/// user has the "admin" tag.
/// </summary>
internal struct QueryResult
{
    public long Count;
    public long Active;
    public long AdminScoreSum;

    public void Add(in QueryResult other)
    {
        Count += other.Count;
        Active += other.Active;
        AdminScoreSum += other.AdminScoreSum;
    }

    public override readonly string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"count={Count} active={Active} admin_score_sum={AdminScoreSum}");
}

/// <summary>
/// Parses newline-delimited documents (ParseMany) and answers the query over them; one per thread. Every document is fully
/// parsed (strict JSON, UTF-8 validated) before its fields are read, where the demo's On-Demand parser reads the
/// fields it needs and skips the others.
/// </summary>
internal sealed class LineParser
{
    private readonly SimdJsonParser _parser = new();

    /// <summary>Whether to answer the query (false: parse only).</summary>
    public static bool Query { get; set; } = true;

    /// <summary>Whether to split the lines and parse them one by one rather than with ParseMany.</summary>
    public static bool OneByOne { get; set; }

    public QueryResult Result;
    public long Documents;
    public long Bytes;
    public long Chunks;

    /// <summary>Parses the lines of <paramref name="text"/>; the last one needs no newline.</summary>
    public void ParseLines(ReadOnlySpan<byte> text)
    {
        Bytes += text.Length;
        Chunks++;
        if (!OneByOne)
        {
            SimdJsonDocumentStream documents = _parser.ParseMany(text);
            SimdJsonError error;
            while (documents.TryMoveNext(out error))
            {
                if (Query)
                {
                    Accumulate(documents.Current, ref Result);
                }
                Documents++;
            }
            if (error != SimdJsonError.None)
            {
                int start = text[..documents.CurrentOffset].LastIndexOf((byte)'\n') + 1;
                int length = text[start..].IndexOf((byte)'\n');
                ReadOnlySpan<byte> line = length < 0 ? text[start..] : text.Slice(start, length);
                throw new InvalidDataException($"invalid document ({error}): {System.Text.Encoding.UTF8.GetString(line[..Math.Min(line.Length, 200)])}");
            }
            return;
        }
        while (!text.IsEmpty)
        {
            int newline = text.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line;
            if (newline < 0)
            {
                line = text;
                text = default;
            }
            else
            {
                line = text[..newline];
                text = text[(newline + 1)..];
            }
            if (line.IndexOfAnyExcept(" \t\r"u8) < 0)
            {
                continue;   // blank line
            }
            SimdJsonError error = _parser.TryParse(line, out SimdJsonElement document);
            if (error != SimdJsonError.None)
            {
                throw new InvalidDataException($"invalid document ({error}): {System.Text.Encoding.UTF8.GetString(line[..Math.Min(line.Length, 200)])}");
            }
            if (Query)
            {
                Accumulate(document, ref Result);
            }
            Documents++;
        }
    }

    /// <summary>The demo's accumulate(): the fields in document order, once each.</summary>
    private static void Accumulate(SimdJsonElement document, ref QueryResult result)
    {
        bool active = false;
        bool admin = false;
        long score = 0;
        foreach (SimdJsonProperty field in document.EnumerateObject())
        {
            ReadOnlySpan<byte> key = field.Utf8Name;
            if (key.SequenceEqual("active"u8))
            {
                active = field.Value.GetBoolean();
            }
            else if (key.SequenceEqual("user"u8))
            {
                foreach (SimdJsonElement tag in field.Value["tags"u8].EnumerateArray())
                {
                    if (tag.GetUtf8String().SequenceEqual("admin"u8))
                    {
                        admin = true;
                    }
                }
            }
            else if (key.SequenceEqual("score"u8))
            {
                score = field.Value.GetInt64();
            }
        }
        result.Count++;
        if (active)
        {
            result.Active++;
            if (admin)
            {
                result.AdminScoreSum += score;
            }
        }
    }
}

