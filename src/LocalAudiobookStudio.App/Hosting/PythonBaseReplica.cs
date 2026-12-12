using System.Security.Cryptography;
using System.Text;

namespace LocalAudiobookStudio.App.Hosting;

/// <summary>Maps declared base files to a private copy before hash and closure checks.</summary>
internal sealed class PythonBaseReplica
{
    private readonly string originalPrefix;
    private readonly string originalExecutable;
    internal const string SearchPathFileName = "python311._pth";
    internal const string SearchPathContents = "python311.zip\nDLLs\nLib\n.\n";
    internal static readonly (long Bytes, string Sha) SearchPathPin = (SearchPathContents.Length,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(SearchPathContents))));

    internal PythonBaseReplica(string originalRoot, string originalExecutable, string root, IEnumerable<string> separatePaths)
    {
        if (root.Contains(';') || Overlaps(root, originalRoot)
            || separatePaths.Any(path => Overlaps(root, path) || Within(path, originalRoot)))
            throw new ArgumentException("The studio Python base must be separate from the configured runtime paths.");
        originalPrefix = Prefix(originalRoot);
        this.originalExecutable = originalExecutable;
        Root = root;
        UsesVenvRedirector = !string.Equals(originalExecutable, Path.Combine(originalRoot, "python.exe"), StringComparison.OrdinalIgnoreCase);
        if (UsesVenvRedirector && (!string.Equals(Path.GetFileName(originalExecutable), "python.exe", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(Path.GetDirectoryName(originalExecutable)), "Scripts", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The studio Python base requires a standard Python 3.11 interpreter or venv redirector.");
    }

    internal string Root { get; }
    internal string Executable => Path.Combine(Root, "python.exe");
    internal string SearchPath => Path.Combine(Root, SearchPathFileName);
    internal bool UsesVenvRedirector { get; }

    internal bool MatchesExecutable(IReadOnlyDictionary<string, (long Bytes, string Sha)> files)
    {
        if (!files.ContainsKey(Executable)) return false;
        if (!UsesVenvRedirector) return true;
        string redirector = Path.Combine(Root, "Lib", "venv", "scripts", "nt", "python.exe");
        return files.TryGetValue(originalExecutable, out var fromVenv)
            && files.TryGetValue(redirector, out var standard) && fromVenv == standard;
    }

    internal string Map(string declaredPath) => declaredPath.StartsWith(originalPrefix, StringComparison.OrdinalIgnoreCase)
        ? Path.Combine(Root, declaredPath[originalPrefix.Length..])
        : declaredPath;

    private static bool Overlaps(string left, string right) => Within(left, right) || Within(right, left);

    private static bool Within(string path, string root) => string.Equals(path, root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Prefix(root), StringComparison.OrdinalIgnoreCase);

    private static string Prefix(string root) => Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
}
