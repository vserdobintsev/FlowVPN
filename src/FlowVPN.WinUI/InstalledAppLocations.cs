namespace FlowVPN;

internal static class InstalledAppLocations
{
    public static Dictionary<string, List<string>> Read(CancellationToken token)
    {
        var packages = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var requested = AppPresets.Definitions.SelectMany(p => p.Components).Select(c => c.Package).Where(p => p.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            foreach (var package in manager.FindPackagesForUser(""))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string name = package.Id.Name;
                    if (!requested.Contains(name))
                        continue;
                    if (!packages.TryGetValue(name, out var paths))
                        packages[name] = paths = [];
                    paths.Add(package.InstalledLocation.Path);
                }
                catch { }
            }
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
        return packages;
    }
}
