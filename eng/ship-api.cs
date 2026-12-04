// Ships the public API at a release: moves every package's PublicAPI.Unshipped.txt entries into PublicAPI.Shipped.txt and
// empties Unshipped. Run it from the repository root as the last commit before tagging a release (docs/publishing.md).
// Usage: dotnet run eng/ship-api.cs
// An Unshipped line "*REMOVED*<entry>" removes <entry> from Shipped. Shipped stays sorted (ordinal) after "#nullable enable";
// each file keeps its line endings. Changes nothing unless every package checks out. Prints one line per package it changed.
#:property PublishAot=false

const string Header = "#nullable enable";
const string Removed = "*REMOVED*";

var src = Path.Combine(Directory.GetCurrentDirectory(), "src");
if (!Directory.Exists(src))
{
    Console.Error.WriteLine("Run this from the repository root (no src folder here).");
    return 2;
}

var problems = 0;
var moved = 0;
var writes = new List<Action>();
var report = new List<string>();
foreach (var project in Directory.GetDirectories(src).Order(StringComparer.Ordinal))
{
    var name = Path.GetFileName(project);
    var shippedPath = Path.Combine(project, "PublicAPI.Shipped.txt");
    var unshippedPath = Path.Combine(project, "PublicAPI.Unshipped.txt");
    if (!File.Exists(shippedPath) || !File.Exists(unshippedPath))
    {
        Console.Error.WriteLine($"{name}: PublicAPI.Shipped.txt or PublicAPI.Unshipped.txt is missing.");
        problems++;
        continue;
    }

    var (shipped, shippedNewLine) = Read(shippedPath);
    var (unshipped, unshippedNewLine) = Read(unshippedPath);
    if (unshipped.Count == 0) continue;

    var entries = new SortedSet<string>(shipped, StringComparer.Ordinal);
    var added = 0;
    var removed = 0;
    foreach (var line in unshipped)
    {
        if (line.StartsWith(Removed, StringComparison.Ordinal))
        {
            var entry = line[Removed.Length..];
            if (!entries.Remove(entry))
            {
                Console.Error.WriteLine($"{name}: Unshipped removes an entry that is not shipped: {entry}");
                problems++;
            }
            else removed++;
        }
        else if (!entries.Add(line))
        {
            Console.Error.WriteLine($"{name}: an Unshipped entry is already shipped: {line}");
            problems++;
        }
        else added++;
    }

    writes.Add(() =>
    {
        Write(shippedPath, entries, shippedNewLine);
        Write(unshippedPath, [], unshippedNewLine);
    });
    moved += added + removed;
    report.Add($"{name}: shipped {added} entries" + (removed > 0 ? $", removed {removed}" : ""));
}

if (problems > 0)
{
    Console.Error.WriteLine($"{problems} problem(s); fix them and run again. No file was changed.");
    return 1;
}

foreach (var write in writes) write();
foreach (var line in report) Console.WriteLine(line);

Console.WriteLine(moved == 0 ? "Nothing to ship: every Unshipped file is empty." : $"Shipped {moved} entries.");
return 0;

// The file's entries (without the header and blank lines) and its line ending.
static (List<string> Entries, string NewLine) Read(string path)
{
    var text = File.ReadAllText(path);
    var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    var entries = text.Split('\n')
        .Select(l => l.TrimEnd('\r'))
        .Where(l => l.Length > 0 && l != Header)
        .ToList();
    return (entries, newLine);
}

static void Write(string path, IEnumerable<string> entries, string newLine) =>
    File.WriteAllText(path, string.Concat(new[] { Header }.Concat(entries).Select(l => l + newLine)));
