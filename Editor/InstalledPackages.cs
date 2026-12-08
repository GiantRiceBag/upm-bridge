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
    }
}
