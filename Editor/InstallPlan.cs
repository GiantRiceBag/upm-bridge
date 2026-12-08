using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UpmBridge.Editor
{
    internal sealed class PlannedPackage
    {
        internal PlannedPackage(string name, RegistryVersion target, InstalledPackage previous, string packagesPath)
        {
            Name = name;
            Target = target;
            Previous = previous;
            Destination = previous?.EmbeddedPath ?? Path.Combine(packagesPath, name);
        }

        internal string Name { get; }
        internal RegistryVersion Target { get; }
        internal InstalledPackage Previous { get; }
        internal string Destination { get; }
        internal string Version => Target?.Manifest.Version ?? Previous.Version;
        internal IReadOnlyDictionary<string, string> Dependencies => Target?.Manifest.Dependencies ?? Previous.Dependencies;
        internal bool NeedsArchive => Target != null &&
                                      (Previous?.IsEmbedded != true || Previous.Version != Version ||
                                       !InstallPlan.DependenciesMatch(Previous.Dependencies, Dependencies));
    }

    internal sealed class InstallPlan
    {
        private const string BridgePackageName = "com.ljw.upm-bridge";

        private InstallPlan(string name, IReadOnlyList<PlannedPackage> packages, string manifestPath,
            string originalManifest, string updatedManifest, IReadOnlyList<string> removedEntries)
        {
            Name = name;
            Packages = packages;
            ManifestPath = manifestPath;
            OriginalManifest = originalManifest;
            UpdatedManifest = updatedManifest;
            RemovedEntries = removedEntries;
        }

        internal string Name { get; }
        internal IReadOnlyList<PlannedPackage> Packages { get; }
        internal string ManifestPath { get; }
        internal string OriginalManifest { get; }
        internal string UpdatedManifest { get; }
        internal IReadOnlyList<string> RemovedEntries { get; }

        internal static InstallPlan Create(string name, string version,
            IReadOnlyDictionary<string, RegistryPackage> catalog, IReadOnlyDictionary<string, InstalledPackage> installed,
            IReadOnlyCollection<string> subscriptions)
        {
            string packagesPath = InstalledPackages.PackagesPath;
            if (name == BridgePackageName)
                throw new InvalidOperationException("UPM Bridge 通过项目的 Git UPM 链接更新。");

            catalog.TryGetValue(name, out RegistryPackage rootPackage);
            RegistryVersion target = rootPackage?.GetVersion(version);
            if (target == null)
                throw new InvalidOperationException($"所选版本 {name}@{version} 在仓库中不可用。");

            installed.TryGetValue(name, out InstalledPackage previous);
            var packages = new Dictionary<string, PlannedPackage>(StringComparer.Ordinal)
            {
                [name] = new PlannedPackage(name, target, previous, packagesPath)
            };
            if (!TryResolveDependencies(packages, catalog, installed, subscriptions, packagesPath, out string conflict))
                throw new InvalidOperationException(conflict);

            PlannedPackage[] ordered = packages.Values.OrderBy(package => package.Name, StringComparer.Ordinal).ToArray();
            string path = Path.Combine(packagesPath, "manifest.json");
            string original = File.ReadAllText(path);
            JObject manifest = JObject.Parse(original);
            var removed = new List<string>();
            if (manifest["dependencies"] is JObject dependencies)
            {
                foreach (PlannedPackage package in ordered)
                {
                    if (dependencies.Remove(package.Name))
                        removed.Add(package.Name);
                }
            }

            string updated = removed.Count == 0 ? original : manifest.ToString(Formatting.Indented) + Environment.NewLine;
            var plan = new InstallPlan(name, ordered, path, original, updated, removed);
            plan.Validate(installed);
            return plan;
        }

        private static bool TryResolveDependencies(Dictionary<string, PlannedPackage> packages,
            IReadOnlyDictionary<string, RegistryPackage> catalog, IReadOnlyDictionary<string, InstalledPackage> installed,
            IReadOnlyCollection<string> subscriptions, string packagesPath, out string conflict)
        {
            var pending = new Dictionary<string, List<(string Version, string RequestedBy)>>(StringComparer.Ordinal);
            foreach (PlannedPackage package in packages.Values)
            {
                foreach (var dependency in package.Dependencies)
                {
                    if (!catalog.ContainsKey(dependency.Key))
                        continue;

                    string requestedBy = $"{package.Name}@{package.Version}";
                    if (packages.TryGetValue(dependency.Key, out PlannedPackage selected))
                    {
                        if (!PackageVersion.MeetsMinimum(selected.Version, dependency.Value))
                        {
                            conflict = $"{requestedBy} 要求 {dependency.Key} {PackageVersion.MinimumLabel(dependency.Value)}，" +
                                       $"当前计划使用 {selected.Version}。";
                            return false;
                        }

                        continue;
                    }

                    if (!pending.TryGetValue(dependency.Key, out var requests))
                    {
                        requests = new List<(string Version, string RequestedBy)>();
                        pending.Add(dependency.Key, requests);
                    }

                    requests.Add((dependency.Value, requestedBy));
                }
            }

            if (pending.Count == 0)
            {
                conflict = FindInstalledConflict(packages, installed);
                return conflict == null;
            }

            var next = pending.OrderBy(item => item.Key, StringComparer.Ordinal).First();
            if (next.Key == BridgePackageName)
            {
                conflict = "UPM Bridge 通过项目的 Git UPM 链接更新。";
                return false;
            }

            installed.TryGetValue(next.Key, out InstalledPackage previous);
            bool pinned = previous?.IsEmbedded == true && subscriptions.Contains(next.Key);
            conflict = null;
            foreach (PlannedPackage candidate in GetCandidates(catalog[next.Key], previous, pinned, next.Value, packagesPath))
            {
                // 更换候选版本时，重新读取当前计划的依赖，旧候选的传递依赖不会参与下一轮。
                packages.Add(next.Key, candidate);
                if (TryResolveDependencies(packages, catalog, installed, subscriptions, packagesPath, out string candidateConflict))
                    return true;

                packages.Remove(next.Key);
                conflict ??= candidateConflict;
            }

            if (conflict == null)
            {
                string requirements = string.Join("，", next.Value.Select(request =>
                    $"{request.RequestedBy} 要求 {PackageVersion.MinimumLabel(request.Version)}"));
                conflict = pinned
                    ? $"{next.Key} 已单独订阅并嵌入 {previous.Version}。{requirements}。"
                    : $"仓库中没有满足要求的 {next.Key} 版本。{requirements}。";
            }

            return false;
        }

        private static IEnumerable<PlannedPackage> GetCandidates(RegistryPackage package, InstalledPackage previous,
            bool pinned, IReadOnlyList<(string Version, string RequestedBy)> requests, string packagesPath)
        {
            if (previous?.IsEmbedded == true && requests.All(request => PackageVersion.MeetsMinimum(previous.Version, request.Version)))
                yield return new PlannedPackage(package.Name, null, previous, packagesPath);

            foreach (string version in package.Versions.Reverse())
            {
                if ((pinned && version != previous.Version) ||
                    !requests.All(request => PackageVersion.MeetsMinimum(version, request.Version)))
                {
                    continue;
                }

                var candidate = new PlannedPackage(package.Name, package.GetVersion(version), previous, packagesPath);
                if (candidate.NeedsArchive)
                    yield return candidate;
            }
        }

        internal static bool DependenciesMatch(IReadOnlyDictionary<string, string> left,
            IReadOnlyDictionary<string, string> right)
        {
            return left.Count == right.Count &&
                   left.All(item => right.TryGetValue(item.Key, out string version) && version == item.Value);
        }

        internal void Validate(IReadOnlyDictionary<string, InstalledPackage> installed)
        {
            if (File.ReadAllText(ManifestPath) != OriginalManifest)
                throw new InvalidOperationException("项目的 Packages/manifest.json 已变化，请重新预览。");

            var byName = Packages.ToDictionary(package => package.Name, StringComparer.Ordinal);
            foreach (PlannedPackage package in Packages)
            {
                installed.TryGetValue(package.Name, out InstalledPackage current);
                if (package.Previous?.Version != current?.Version ||
                    package.Previous?.EmbeddedPath != current?.EmbeddedPath ||
                    (current?.IsEmbedded == true && !DependenciesMatch(package.Previous.Dependencies, current.Dependencies)))
                {
                    throw new InvalidOperationException($"{package.Name} 的安装状态已变化，请重新预览。");
                }

                if (current?.IsEmbedded == true)
                {
                    if ((PhysicalPackageFiles.GetAttributes(package.Destination) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException($"{package.Name} 的嵌入包目录是链接，无法替换。");
                }
                else if (Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(package.Destination))
                             .Any(entry => string.Equals(entry, package.Destination, StringComparison.OrdinalIgnoreCase)))
                {
                    // Unity 会把 Packages 下的单个路径解析到已挂载的 UPM 包。父目录枚举只检查磁盘上的冲突。
                    throw new IOException($"安装位置已被其他文件占用（{package.Destination}）。");
                }
            }

            string conflict = FindInstalledConflict(byName, installed);
            if (conflict != null)
                throw new InvalidOperationException(conflict);
        }

        private static string FindInstalledConflict(IReadOnlyDictionary<string, PlannedPackage> planned,
            IReadOnlyDictionary<string, InstalledPackage> installed)
        {
            foreach (PlannedPackage package in planned.Values)
            {
                foreach (var dependency in package.Dependencies)
                {
                    if (!planned.ContainsKey(dependency.Key) &&
                        installed.TryGetValue(dependency.Key, out InstalledPackage external) &&
                        external.IsEmbedded && !PackageVersion.MeetsMinimum(external.Version, dependency.Value))
                    {
                        return $"{package.Name}@{package.Version} 要求 {dependency.Key} " +
                               $"{PackageVersion.MinimumLabel(dependency.Value)}。项目中已嵌入 {external.Version}。";
                    }
                }
            }

            foreach (var dependent in installed)
            {
                if (planned.ContainsKey(dependent.Key))
                    continue;

                foreach (var dependency in dependent.Value.Dependencies)
                {
                    if (planned.TryGetValue(dependency.Key, out PlannedPackage replacement) &&
                        !PackageVersion.MeetsMinimum(replacement.Version, dependency.Value))
                    {
                        return $"{dependent.Key}@{dependent.Value.Version} 要求 {dependency.Key} " +
                               $"{PackageVersion.MinimumLabel(dependency.Value)}，本次操作将使用 {replacement.Version}。";
                    }
                }
            }

            return null;
        }
    }
}
