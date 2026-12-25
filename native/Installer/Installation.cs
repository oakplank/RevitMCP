using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace RevitMCP.Setup;

internal sealed class Installation
{
    public const string Product = Target.Year == 2025 ? "Revit 2025 (.NET 8)" : "Revit 2027";
    private const string AddinId = "79D3016A-CE09-4D83-AEA5-80D8C1061E44";
    private readonly string directory;
    private readonly string manifest;
    private readonly string receipt;

    public string Command => Path.Combine(directory, "RevitMCP.exe");
    public bool Installed => File.Exists(receipt);
    public string? CompatibilityWarning { get; }
    public string? LocationNotice { get; }
    public bool Downgrade => Version.TryParse(InstalledVersion, out var installed) && installed > Version.Parse(Target.Version);

    public string? InstalledVersion
    {
        get
        {
            if (!File.Exists(Command)) return null;
            try
            {
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Command);
                string? version = string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
                if (string.IsNullOrWhiteSpace(version)) return null;
                version = version.Trim();
                int plus = version.IndexOf('+');
                if (plus >= 0) version = version[..plus].Trim();
                return version.Length == 0 ? null : version;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    public Installation(string? root = null)
    {
        string local = root == null ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Path.Combine(root, "LocalAppData");
        string roaming = root == null ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Path.Combine(root, "AppData");
        if (!Path.IsPathFullyQualified(local) || !Path.IsPathFullyQualified(roaming))
            throw new ArgumentException("Setup needs absolute paths for the current user's application folders.");

        directory = Path.GetFullPath(Path.Combine(local, "RevitMCP", Target.Year.ToString()));
        manifest = Path.Combine(roaming, "Autodesk", "Revit", "Addins", Target.Year.ToString(), "RevitMCP.addin");
        receipt = Path.Combine(directory, "RevitMCP.installed");
        string revit = Path.Combine(root ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Autodesk", $"Revit {Target.Year}", "Revit.exe");
        if (!File.Exists(revit))
            LocationNotice = $"Revit {Target.Year} was not found in the default folder. Check the year before installing.";
#if REVIT2025
        // The 2025.5 update changed the host runtime without changing the add-in folder.
        if (File.Exists(revit) && System.Diagnostics.FileVersionInfo.GetVersionInfo(revit) is
            { FileMajorPart: 25, FileMinorPart: >= 5 })
            CompatibilityWarning = "Revit 2025.5 or later uses .NET 10. This .NET 8 build has not been verified on that update.";
#endif
    }

    public string Config(AccessMode access = AccessMode.Model, ToolMode mode = ToolMode.Discover, int deferAfter = 0) => JsonSerializer.Serialize(new
    {
        mcpServers = new Dictionary<string, object>
        {
            [Target.ServerName] = new { command = Command, args = Target.LaunchArgs(access, mode, deferAfter: deferAfter) }
        }
    }, new JsonSerializerOptions { WriteIndented = true });

    public object StatusReport()
    {
        bool installed = Installed;
        bool matches = false;
        string? mismatch = null;
        string detail;
        if (!installed)
        {
            detail = HasOrphanedInstallationFiles() ? "corrupt_or_foreign" : "not_installed";
        }
        else
        {
            try
            {
                CheckInstallation();
                matches = true;
                detail = "current";
            }
            catch (Exception error)
            {
                mismatch = error.Message;
                detail = IsForeignOrCorrupt() ? "corrupt_or_foreign" : "update_or_repair_needed";
            }
        }
        return new
        {
            product = Product,
            revit_year = Target.Year,
            package_version = Target.Version,
            installed,
            installed_version = InstalledVersion,
            matches_package = matches,
            status_detail = detail,
            mismatch_reason = mismatch,
            install_directory = directory,
            command = Command,
            manifest_path = manifest,
            manifest_exists = File.Exists(manifest),
            addin_locked = Locked(Path.Combine(directory, "RevitMCP.Addin.dll")),
            bridge_locked = Locked(Command) || Locked(Path.Combine(directory, "RevitMCP.dll")),
            downgrade = Downgrade,
            location_notice = LocationNotice,
            compatibility_warning = CompatibilityWarning
        };
    }

    private static bool Locked(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            // Image-mapped DLLs in Revit allow read-only opens after mapping,
            // so probe ReadWrite without writing to detect live Revit locks.
            using var probe = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private XElement ReadManifest()
    {
        var xml = XElement.Load(manifest);
        // Older custom roots may have used forward slashes in the assembly path.
        var path = xml.Element("AddIn")?.Element("Assembly");
        if (path is { HasElements: false } && path.Value.Contains('/'))
            path.Value = path.Value.Replace('/', Path.DirectorySeparatorChar);
        return xml;
    }

    private bool IsForeignOrCorrupt()
    {
        try
        {
            if (!File.Exists(receipt) || File.ReadAllText(receipt) != AddinId) return true;
            if (!File.Exists(manifest)) return false;
            var addin = ReadManifest().Element("AddIn");
            if (addin == null) return true;
            return addin.Element("AddInId")?.Value != AddinId ||
                addin.Element("Assembly")?.Value != Path.Combine(directory, "RevitMCP.Addin.dll");
        }
        catch (Exception)
        {
            return true;
        }
    }

    private bool HasOrphanedInstallationFiles()
    {
        if (Directory.Exists(directory))
        {
            try
            {
                using var zip = OpenPackage();
                if (zip.Entries.Any(entry => File.Exists(Path.Combine(directory, entry.Name)))) return true;
            }
            catch (Exception) { }
        }
        if (!File.Exists(manifest)) return false;
        try
        {
            var addin = XElement.Load(manifest).Element("AddIn");
            if (addin == null) return false;
            return addin.Element("AddInId")?.Value == AddinId ||
                addin.Element("Assembly")?.Value == Path.Combine(directory, "RevitMCP.Addin.dll");
        }
        catch (Exception)
        {
            return true;
        }
    }

    private XElement Manifest() => new("RevitAddIns",
        new XElement("AddIn", new XAttribute("Type", "Application"),
            new XElement("Name", "RevitMCP"),
            new XElement("Assembly", Path.Combine(directory, "RevitMCP.Addin.dll")),
            new XElement("AddInId", AddinId),
            new XElement("FullClassName", "RevitMCP.Addin.App"),
            new XElement("VendorId", "RVMC"),
            new XElement("AllowLoadingIntoExistingSession", "Yes")),
        Target.Year == 2025 ? null : new XElement("ManifestSettings", new XElement("UseRevitContext", "False")));

    public void Apply(bool install)
    {
        using var mutex = new Mutex(true, $@"Local\RevitMCP.Setup.{Target.Year}.{AddinId}", out bool acquired);
        if (!acquired) throw new InvalidOperationException("Another copy of RevitMCP Setup is running.");
        try { ApplyPackage(install); }
        finally { mutex.ReleaseMutex(); }
    }

    private static ZipArchive OpenPackage() => new(
        typeof(Installation).Assembly.GetManifestResourceStream("RevitMCP.zip")
            ?? throw new InvalidDataException("The setup file has no payload. Build it with native\\package.ps1."));

    internal void CheckInstallation()
    {
        if (!Installed || File.ReadAllText(receipt) != AddinId || !File.Exists(manifest) ||
            !XNode.DeepEquals(ReadManifest(), Manifest()))
            throw new IOException("RevitMCP is missing or the add-in registration changed. Install or repair it first.");
        // Setup starts the installed bridge. Check the files against this package
        // instead of trusting a receipt or a filename alone.
        using var zip = OpenPackage();
        foreach (var entry in zip.Entries)
        {
            var path = Path.Combine(directory, entry.Name);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Missing or linked file: {entry.Name}. Run Update or repair.");
            using var installed = File.OpenRead(path);
            using var packaged = entry.Open();
            if (installed.Length != entry.Length || !SHA256.HashData(installed).SequenceEqual(SHA256.HashData(packaged)))
                throw new IOException($"{entry.Name} differs from this package. Run Update or repair.");
        }
    }

    private void ApplyPackage(bool install)
    {
        using var zip = OpenPackage();
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.Name != entry.FullName || entry.Name is "" or "." or ".." ||
                entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("The package contains an invalid filename.");
            files.Add(Path.Combine(directory, entry.Name), entry);
        }

        // A missing manifest can be repaired. Never take over someone else's files.
        if (Installed ? File.ReadAllText(receipt) != AddinId : files.Keys.Any(File.Exists))
            throw new IOException($"Setup cannot identify the files in {directory}. Move them aside and try again.");
        var xml = Manifest();
        if (File.Exists(manifest) && !XNode.DeepEquals(ReadManifest(), xml))
            throw new IOException($"Another manifest exists at {manifest}. Move it aside and try again.");
        if (!install && !Installed && !File.Exists(manifest)) return;

        // Stage each replacement on its destination volume. Register the add-in last.
        var paths = files.Keys.Append(receipt).ToList();
        if (!install) paths.Insert(0, manifest);
        else if (!File.Exists(manifest)) paths.Add(manifest);
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
                throw new IOException($"A folder is blocking setup at {path}.");
            if (!File.Exists(path)) continue;
            if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Setup cannot replace a read-only file or link at {path}.");
            if (Locked(path))
                throw new IOException($"Setup cannot replace {Path.GetFileName(path)}. Close Revit and your MCP client, then try again.");
        }

        string suffix = "." + Guid.NewGuid().ToString("N");
        string Staged(string path) => path + suffix + ".tmp";
        string Backup(string path) => path + suffix + ".bak";
        var replaced = new Stack<string>();
        try
        {
            if (install)
            {
                Directory.CreateDirectory(directory);
                Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
                foreach (var (path, entry) in files) entry.ExtractToFile(Staged(path));
                File.WriteAllText(Staged(receipt), AddinId);
                if (paths.Contains(manifest)) xml.Save(Staged(manifest));
            }
            foreach (string path in paths)
            {
                if (install && File.Exists(path)) File.Replace(Staged(path), path, Backup(path));
                else if (install) File.Move(Staged(path), path);
                else if (File.Exists(path)) File.Move(path, Backup(path));
                else continue;
                replaced.Push(path);
            }
        }
        catch
        {
            foreach (string path in replaced)
            {
                if (File.Exists(Backup(path))) File.Move(Backup(path), path, overwrite: true);
                else if (install) File.Delete(path);
            }
            throw;
        }
        finally
        {
            if (install) foreach (string path in paths.Where(path => File.Exists(Staged(path)))) File.Delete(Staged(path));
        }
        foreach (string path in replaced) File.Delete(Backup(path));
        if (!install && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }
}
