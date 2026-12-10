using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace UpmBridge.Editor
{
    internal sealed class InstalledPackage
    {
        internal InstalledPackage(string version, IReadOnlyDictionary<string, string> dependencies, string embeddedPath)
        {
            Version = version;
            Dependencies = dependencies;
            EmbeddedPath = embeddedPath;
        }

        internal string Version { get; }
        internal IReadOnlyDictionary<string, string> Dependencies { get; }
        internal string EmbeddedPath { get; }
        internal bool IsEmbedded => EmbeddedPath != null;
    }

    internal static class InstalledPackages
    {
        internal static string ProjectPath => Path.GetDirectoryName(Application.dataPath);
        internal static string PackagesPath => Path.Combine(ProjectPath, "Packages");

        internal static Dictionary<string, InstalledPackage> Read()
        {
            var result = new Dictionary<string, InstalledPackage>(StringComparer.Ordinal);
            foreach (PackageInfo package in PackageInfo.GetAllRegisteredPackages())
            {
                if (!PackageManifest.IsValidName(package.name) || package.source == PackageSource.Embedded)
                    continue;

                var dependencies = (package.dependencies ?? Array.Empty<DependencyInfo>()).ToDictionary(
                    dependency => dependency.name, dependency => dependency.version, StringComparer.Ordinal);
                result[package.name] = new InstalledPackage(package.version, dependencies, null);
            }

            foreach (string directory in Directory.EnumerateDirectories(PackagesPath))
            {
                string path = Directory.EnumerateFiles(directory, "package.json").FirstOrDefault();
                if (path == null)
                    continue;

                PackageManifest manifest = new PackageManifest(JObject.Parse(PhysicalPackageFiles.ReadManifest(path)));
                if (!PackageManifest.IsValidName(manifest.Name) || !PackageVersion.IsValid(manifest.Version))
                    throw new InvalidDataException($"嵌入包的包名或版本无效（{path}）。");

                if (result.TryGetValue(manifest.Name, out InstalledPackage existing) && existing.IsEmbedded)
                    throw new InvalidDataException($"Packages 中存在多个名为 {manifest.Name} 的嵌入包。");

                result[manifest.Name] = new InstalledPackage(manifest.Version, manifest.Dependencies, directory);
            }

            return result;
        }

        internal static HashSet<string> FindSubscriptionDependencies(IReadOnlyCollection<string> subscriptions,
            IReadOnlyDictionary<string, InstalledPackage> installed)
        {
            HashSet<string> dependencies = CollectDependencies(subscriptions, installed);
            dependencies.ExceptWith(subscriptions);
            return dependencies;
        }

        internal static HashSet<string> FindUnsubscriptionCandidates(string root,
            IReadOnlyDictionary<string, InstalledPackage> installed)
        {
            HashSet<string> candidates = CollectDependencies(new[] { root }, installed);
            var otherPackages = installed.Keys.Where(name => !candidates.Contains(name));
            candidates.ExceptWith(CollectDependencies(otherPackages, installed));
            candidates.Add(root);
            return candidates;
        }

        private static HashSet<string> CollectDependencies(IEnumerable<string> roots,
            IReadOnlyDictionary<string, InstalledPackage> installed)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(roots);
            while (pending.Count > 0)
            {
                string name = pending.Pop();
                if (!visited.Add(name) || !installed.TryGetValue(name, out InstalledPackage package))
                    continue;

                foreach (string dependency in package.Dependencies.Keys)
                    pending.Push(dependency);
            }

            return visited;
        }
    }
}
