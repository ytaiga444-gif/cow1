using System.Text;

namespace Cow.Core.Files;

/// <summary>テキストファイルの文字コード・BOM・改行コード。既存ファイルはこれを保ったまま書き戻す。</summary>
public sealed record TextFormat(Encoding Encoding, bool Bom, string NewLine)
{
    public string EncodingName => Encoding.CodePage switch
    {
        65001 => Bom ? "UTF-8 (BOM)" : "UTF-8",
        1200 => "UTF-16 LE",
        1201 => "UTF-16 BE",
        932 => "Shift_JIS",
        _ => Encoding.WebName,
    };

    public string NewLineName => NewLine == "\r\n" ? "CRLF" : "LF";
}

public sealed record TextContent(string Text, TextFormat Format);

public static class TextFileCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    static TextFileCodec()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static Encoding ShiftJis => Encoding.GetEncoding(932);

    /// <summary>先頭 8KB に NUL があればバイナリとみなす（UTF-16 の BOM 付きは除く）。</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            return false;
        return bytes[..Math.Min(bytes.Length, 8192)].Contains((byte)0);
    }

    /// <summary>BOM → 厳密な UTF-8 → Shift_JIS の順で判定して読む。</summary>
    public static TextContent Decode(byte[] bytes, string defaultNewLine)
    {
        Encoding enc;
        bool bom = false;
        int skip = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { enc = new UTF8Encoding(true); bom = true; skip = 3; }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { enc = new UnicodeEncoding(false, true); bom = true; skip = 2; }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { enc = new UnicodeEncoding(true, true); bom = true; skip = 2; }
        else
        {
            try { StrictUtf8.GetString(bytes); enc = new UTF8Encoding(false); }
            catch (DecoderFallbackException) { enc = ShiftJis; }
        }
        string text = enc.GetString(bytes, skip, bytes.Length - skip);
        return new TextContent(text, new TextFormat(enc, bom, DetectNewLine(text) ?? defaultNewLine));
    }

    /// <summary>CRLF と LF のうち多いほう。改行がなければ null。</summary>
    public static string? DetectNewLine(string text)
    {
        int crlf = 0, lf = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            if (i > 0 && text[i - 1] == '\r') crlf++; else lf++;
        }
        if (crlf == 0 && lf == 0) return null;
        return crlf >= lf ? "\r\n" : "\n";
    }

    public static string NormalizeNewLines(string text, string newLine)
    {
        string lf = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return newLine == "\n" ? lf : lf.Replace("\n", newLine);
    }

    public static byte[] Encode(string text, TextFormat format)
    {
        byte[] body = format.Encoding.GetBytes(text);
        if (!format.Bom) return body;
        byte[] pre = format.Encoding.GetPreamble();
        if (pre.Length == 0) return body;
        var all = new byte[pre.Length + body.Length];
        pre.CopyTo(all, 0);
        body.CopyTo(all, pre.Length);
        return all;
    }

    /// <summary>設定値（"utf-8", "utf-8-bom", "shift_jis"）と改行（"crlf"/"lf"）から新規ファイルの形式を作る。</summary>
    public static TextFormat NewFileFormat(string encoding, string lineEnding)
    {
        string nl = lineEnding.Equals("lf", StringComparison.OrdinalIgnoreCase) ? "\n" : "\r\n";
        return encoding.ToLowerInvariant() switch
        {
            "utf-8-bom" or "utf8bom" => new TextFormat(new UTF8Encoding(true), true, nl),
            "shift_jis" or "sjis" or "cp932" => new TextFormat(ShiftJis, false, nl),
            _ => new TextFormat(new UTF8Encoding(false), false, nl),
        };
    }

    /// <summary>この形式で表せない文字が含まれていないか（Shift_JIS で絵文字など）。</summary>
    public static bool CanEncode(string text, TextFormat format)
    {
        if (format.Encoding.CodePage is 65001 or 1200 or 1201) return true;
        var strict = Encoding.GetEncoding(format.Encoding.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try { strict.GetBytes(text); return true; }
        catch (EncoderFallbackException) { return false; }
    }
}
