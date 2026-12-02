using System.Text;

namespace GolfzonExport;

/// <summary>Duplicates every write to a second writer, so redirecting Console.Out/Error here also
/// captures CLI output to a log file without touching the dozens of existing Console.WriteLine call
/// sites. Also stamps every non-blank line with a wall-clock timestamp: a copied/pasted/emailed log
/// keeps no filesystem metadata, and a batch run spanning hours (or a client-reported "it just
/// stopped") is otherwise impossible to place on a clock after the fact.</summary>
public sealed class TeeTextWriter(TextWriter primary, TextWriter secondary) : TextWriter
{
    public override Encoding Encoding => primary.Encoding;

    // TextWriter's base implementations of WriteLine(string)/WriteLine()/Write(char[]) all funnel down
    // to Write(char), so Write(char) alone is enough to catch every write path *correctly* - but not
    // efficiently. The log StreamWriter runs with AutoFlush=true (so a crash never loses the tail),
    // which means one disk flush per Write call: routing whole lines through Write(char) turned ~4,100
    // flushes into ~372,000 for the texture stage and cost +36% wall clock (176.9s -> 240.4s, measured
    // 2026-08-03). So the string/line overloads are handled whole - one Write per target per call -
    // and Write(char) stays only as the correct fallback for stray chars like the base class's newline.
    private bool _atLineStart = true;

    // Needed now that the export loop can run several worker-dispatch lanes concurrently
    // (Program.cs's --workers pool): every lane calls Console.WriteLine from its own thread, and
    // without this two lanes' writes could interleave mid-line or corrupt _atLineStart (e.g. one
    // lane's prefix landing inside another lane's text, or a line missing its prefix entirely).
    private readonly object _lock = new();

    private static string Stamp() => $"[{DateTime.Now:HH:mm:ss.fff}] ";

    public override void Write(char value)
    {
        lock (_lock)
        {
            if (_atLineStart && value is not ('\n' or '\r'))
            {
                var prefix = Stamp();
                primary.Write(prefix);
                secondary.Write(prefix);
                _atLineStart = false;
            }

            primary.Write(value);
            secondary.Write(value);

            if (value == '\n') _atLineStart = true;
        }
    }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;

        lock (_lock)
        {
            // Stamp every line the payload starts, keeping _atLineStart consistent with Write(char) so
            // a mix of the two still produces exactly one prefix per line.
            var sb = new StringBuilder(value.Length + 16);
            foreach (var c in value)
            {
                if (_atLineStart && c is not ('\n' or '\r'))
                {
                    sb.Append(Stamp());
                    _atLineStart = false;
                }
                sb.Append(c);
                if (c == '\n') _atLineStart = true;
            }

            var text = sb.ToString();
            primary.Write(text);
            secondary.Write(text);
        }
    }

    // Without this, the base class splits every line into Write(string) + a char-by-char newline,
    // costing three flushes per line instead of one.
    public override void WriteLine(string? value) => Write((value ?? "") + Environment.NewLine);

    public override void Flush()
    {
        lock (_lock)
        {
            primary.Flush();
            secondary.Flush();
        }
    }
}
