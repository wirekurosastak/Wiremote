namespace Wiremote.Security;

/// <summary>Crockford base32: no I, L, O or U, so links can be read aloud and typed.</summary>
public static class Base32
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>Encodes the first <paramref name="chars"/> * 5 bits of <paramref name="data"/>.</summary>
    public static string Encode(ReadOnlySpan<byte> data, int chars)
    {
        if (data.Length * 8 < chars * 5) throw new ArgumentException("not enough data");
        var result = new char[chars];
        for (int i = 0; i < chars; i++)
        {
            int value = 0;
            for (int bit = i * 5; bit < i * 5 + 5; bit++)
                value = value << 1 | data[bit / 8] >> (7 - bit % 8) & 1;
            result[i] = Alphabet[value];
        }
        return new string(result);
    }

    /// <summary>Upper-cases, drops dashes and spaces, and reads O as 0 and I or L as 1.</summary>
    public static string Normalize(string s) => string.Concat(s.ToUpperInvariant()
        .Where(c => c != '-' && !char.IsWhiteSpace(c))
        .Select(c => c switch { 'O' => '0', 'I' or 'L' => '1', _ => c }));
}
