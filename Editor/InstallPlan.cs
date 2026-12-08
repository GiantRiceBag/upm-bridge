using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UpmBridge.Editor
{
    internal sealed class PlannedPackage
    {
        internal PlannedPackage(RegistryVersion target, InstalledPackage previous, string requestedBy, string packagesPath)
        {
            Target = target;
            Previous = previous;
            RequestedBy = requestedBy;
            Destination = previous?.EmbeddedPath ?? Path.Combine(packagesPath, target.Manifest.Name);
        }

        internal RegistryVersion Target { get; }
        internal InstalledPackage Previous { get; }
        internal string RequestedBy { get; }
        internal string Name => Target.Manifest.Name;
        internal string Version => Target.Manifest.Version;
        internal string Destination { get; }
        internal bool NeedsArchive => Previous?.IsEmbedded != true || Previous.Version != Version ||
                                      !InstallPlan.DependenciesMatch(Previous.Dependencies, Target.Manifest.Dependencies);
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

        internal static async Task<InstallPlan> CreateAsync(string name, string version, RegistryClient registry,
            IReadOnlyDictionary<string, RegistryPackage> catalog, IReadOnlyDictionary<string, InstalledPackage> installed,
            IReadOnlyCollection<string> subscriptions, CancellationToken token)
        {
            string packagesPath = InstalledPackages.PackagesPath;
            var pending = new Queue<(string Name, string Version, string RequestedBy)>();
            var packages = new Dictionary<string, PlannedPackage>(StringComparer.Ordinal);
            pending.Enqueue((name, version, "所选版本"));

            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var requirement = pending.Dequeue();
                if (packages.TryGetValue(requirement.Name, out PlannedPackage planned))
                {
                    if (planned.Version != requirement.Version)
                    {
                        throw new InvalidOperationException(
                            $"{requirement.Name} 存在版本冲突。\n" +
                            $"{planned.RequestedBy} 要求 {planned.Version}，{requirement.RequestedBy} 要求 {requirement.Version}。");
                    }

                    continue;
                }

                if (requirement.Name == BridgePackageName)
                    throw new InvalidOperationException("UPM Bridge 通过项目的 Git UPM 链接更新。");

                installed.TryGetValue(requirement.Name, out InstalledPackage previous);
                if (requirement.Name != name && subscriptions.Contains(requirement.Name) &&
                    previous?.IsEmbedded == true && previous.Version != requirement.Version)
                {
                    throw new InvalidOperationException(
                        $"{requirement.RequestedBy} 要求 {requirement.Name}@{requirement.Version}。" +
                        $"项目已订阅该包并嵌入 {previous.Version}。");
                }

                if (!catalog.TryGetValue(requirement.Name, out RegistryPackage package))
                    package = await registry.ReadPackageAsync(requirement.Name, token).ConfigureAwait(false);

                RegistryVersion target = package?.GetVersion(requirement.Version);
                if (target == null)
                {
                    throw new InvalidOperationException(
                        $"{requirement.RequestedBy} 所需的 {requirement.Name}@{requirement.Version} 在仓库中不可用。");
                }

                packages.Add(requirement.Name, new PlannedPackage(target, previous, requirement.RequestedBy, packagesPath));
                foreach (var dependency in target.Manifest.Dependencies)
                {
                    if (registry.IsInScope(dependency.Key))
                        pending.Enqueue((dependency.Key, dependency.Value, $"{requirement.Name}@{requirement.Version}"));
                }
            }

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

                foreach (var dependency in package.Target.Manifest.Dependencies)
                {
                    if (!byName.ContainsKey(dependency.Key) &&
                        installed.TryGetValue(dependency.Key, out InstalledPackage external) &&
                        external.IsEmbedded && external.Version != dependency.Value)
                    {
                        throw new InvalidOperationException(
                            $"{package.Name}@{package.Version} 要求 {dependency.Key}@{dependency.Value}。" +
                            $"项目中已嵌入 {external.Version}。");
                    }
                }
            }

            foreach (var dependent in installed)
            {
                if (byName.ContainsKey(dependent.Key))
                    continue;

                foreach (var dependency in dependent.Value.Dependencies)
                {
                    if (byName.TryGetValue(dependency.Key, out PlannedPackage replacement) &&
                        replacement.Previous?.Version != replacement.Version &&
                        replacement.Version != dependency.Value)
                    {
                        throw new InvalidOperationException(
                            $"{dependent.Key}@{dependent.Value.Version} 要求 {dependency.Key}@{dependency.Value}，" +
                            $"本次操作将使用 {replacement.Version}。");
                    }
                }
            }
        }
    }
}
