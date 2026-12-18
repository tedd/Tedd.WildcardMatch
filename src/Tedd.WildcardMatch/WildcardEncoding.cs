namespace Tedd;

/// <summary>Specifies the character encoding of byte-span inputs and patterns.</summary>
public enum WildcardEncoding
{
    /// <summary>UTF-8 encoded bytes (default).</summary>
    Utf8 = 0,

    /// <summary>Single-byte ASCII encoded bytes (1 byte per character).</summary>
    Ascii = 1,

    /// <summary>UTF-16 little-endian encoded bytes (2 bytes per UTF-16 code unit).</summary>
    Utf16 = 2,

#pragma warning disable CA1069 // Intentional alias matching System.Text.Encoding.Unicode.
    /// <summary>UTF-16 little-endian encoded bytes. Alias for <see cref="Utf16"/>.</summary>
    Unicode = Utf16,
#pragma warning restore CA1069

    /// <summary>UTF-16 big-endian encoded bytes (2 bytes per UTF-16 code unit).</summary>
    Utf16BigEndian = 3,
}
