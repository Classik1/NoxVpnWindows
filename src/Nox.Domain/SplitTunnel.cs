namespace Nox.Domain;

public static class SplitTunnel
{
    public static string[] Normalize(IEnumerable<string>? paths)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in paths ?? [])
        {
            var path = raw.Trim();
            if (path.Length == 0) continue;
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
                !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                path.Any(char.IsControl) || path.Contains('*') || path.Contains('?') ||
                path.Length > 1024 || path.Skip(2).Contains(':'))
                throw new NoxException("Для исключения нужен полный путь к локальному EXE-файлу.");
            result.Add(Path.GetFullPath(path));
            if (result.Count > 100) throw new NoxException("Можно исключить до 100 приложений.");
        }
        return result.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
