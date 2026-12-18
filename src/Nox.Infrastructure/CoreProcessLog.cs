using System.Text;
using System.Text.RegularExpressions;

namespace Nox.Infrastructure;

/// <summary>Bounded in-memory errors only. Never persists raw core output or credentials.</summary>
internal sealed class CoreProcessLog(IEnumerable<string> secrets)
{
    private readonly object gate = new();
    private readonly string[] sensitive = secrets.Where(s => !string.IsNullOrEmpty(s))
        .Distinct().OrderByDescending(s => s.Length).ToArray();
    private readonly Queue<string> lines = new();
    private readonly StringBuilder[] pending = [new(), new()];
    private readonly bool[] droppingLine = [false, false];
    public void Append(char[] buffer, int length, int channel = 0)
    {
        lock (gate)
        {
            for (var i = 0; i < length; i++)
            {
                var c = buffer[i];
                if (c == '\n')
                {
                    if (!droppingLine[channel]) Record(pending[channel].ToString());
                    pending[channel].Clear(); droppingLine[channel] = false;
                }
                else if (pending[channel].Length < 4096 && !droppingLine[channel]) pending[channel].Append(c);
                else { pending[channel].Clear(); droppingLine[channel] = true; }
            }
        }
    }
    public void Complete(int channel = 0)
    {
        lock (gate)
        {
            if (!droppingLine[channel] && pending[channel].Length > 0) Record(pending[channel].ToString());
            pending[channel].Clear();
        }
    }
    private void Record(string line)
    {
        line = Regex.Replace(line, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        if (!Regex.IsMatch(line, @"fatal|error|failed|cannot|denied|panic|unable", RegexOptions.IgnoreCase)) return;
        foreach (var secret in sensitive) line = line.Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase);
        line = Regex.Replace(line, @"[a-z][a-z0-9+.-]*://[^\s""<>]+", "[link]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b", "[id]", RegexOptions.IgnoreCase);
        line = Regex.Replace(line, @"\b(password|pass|uuid|token|private[_-]?key)\b\s*[""':= ]+\s*[^,\s}]+", "$1=[redacted]", RegexOptions.IgnoreCase);
        line = line.Trim();
        if (line.Length > 400) line = line[..400] + "…";
        if (lines.Count == 4) lines.Dequeue();
        lines.Enqueue(line);
    }
    public string Summary
    {
        get { lock (gate) return lines.LastOrDefault() ?? ""; }
    }
}
