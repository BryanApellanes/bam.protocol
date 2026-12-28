using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// Pins bam.protocol#226 and bam.protocol#383: <see cref="LogText.Escape"/> turns every character that could break a
/// log line into a visible escape, escapes the backslash so an escape can't be forged, and accepts null.
/// </summary>
[UnitTestMenu("LogText should")]
public class LogTextShould : UnitTestMenuContainer
{
    [UnitTest]
    public void EscapeLineBreaksTabsAndControlCharacters()
    {
        When.A<string>("escapes CR, LF, tab, C0, DEL, C1 and the Unicode line and paragraph separators",
            () => "escapes",
            (_) => new EscapeOutcome(
                LogText.Escape("bad\r\n[ERROR] forged entry"),
                LogText.Escape("a\tb"),
                LogText.Escape("nul\0bell\a esc\u001b del\u007f"),
                LogText.Escape("next\u0085line csi\u009b"),
                LogText.Escape("line\u2028para\u2029end")))
            .TheTest
            .ShouldPass<EscapeOutcome>((because, outcome) =>
            {
                because.ItsTrue($"CR and LF become \\r and \\n ({outcome.LineBreaks})", outcome.LineBreaks == "bad\\r\\n[ERROR] forged entry");
                because.ItsTrue($"tab becomes \\t ({outcome.Tab})", outcome.Tab == "a\\tb");
                because.ItsTrue($"other C0 characters and DEL become \\uXXXX ({outcome.C0AndDel})", outcome.C0AndDel == "nul\\u0000bell\\u0007 esc\\u001B del\\u007F");
                because.ItsTrue($"C1 characters, NEL included, become \\uXXXX ({outcome.C1})", outcome.C1 == "next\\u0085line csi\\u009B");
                because.ItsTrue($"U+2028 and U+2029 become \\uXXXX ({outcome.Separators})", outcome.Separators == "line\\u2028para\\u2029end");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void EscapeTheBackslashSoAnEscapeCannotBeForged()
    {
        When.A<string>("escapes text that already holds a backslash escape next to a real line break",
            () => "backslash",
            (_) => new BackslashOutcome(LogText.Escape(@"C:\path\n"), LogText.Escape("\\n\n")))
            .TheTest
            .ShouldPass<BackslashOutcome>((because, outcome) =>
            {
                because.ItsTrue($"a backslash becomes \\\\ ({outcome.Path})", outcome.Path == @"C:\\path\\n");
                because.ItsTrue($"a literal \\n reads differently from an escaped line break ({outcome.LiteralThenReal})", outcome.LiteralThenReal == @"\\n\n");
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    [UnitTest]
    public void AcceptNullAndLeavePlainTextAlone()
    {
        const string plain = "alice@example.com issuer 'bam' — ünïcode ok";
        When.A<string>("escapes null, empty and plain text",
            () => "plain",
            (_) => new PlainOutcome(LogText.Escape(null), LogText.Escape(string.Empty), LogText.Escape(plain)))
            .TheTest
            .ShouldPass<PlainOutcome>((because, outcome) =>
            {
                because.ItsTrue("null becomes an empty string", outcome.Null == string.Empty);
                because.ItsTrue("empty stays empty", outcome.Empty == string.Empty);
                because.ItsTrue($"plain text is returned unchanged ({outcome.Plain})", outcome.Plain == plain);
            })
            .SoBeHappy()
            .UnlessItFailed();
    }

    private sealed record EscapeOutcome(string LineBreaks, string Tab, string C0AndDel, string C1, string Separators);

    private sealed record BackslashOutcome(string Path, string LiteralThenReal);

    private sealed record PlainOutcome(string Null, string Empty, string Plain);
}
