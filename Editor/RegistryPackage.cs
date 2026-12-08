using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace UpmBridge.Editor
{
    internal sealed class RegistryVersion
    {
        internal RegistryVersion(PackageManifest manifest, JObject distribution)
        {
            Manifest = manifest;
            Tarball = (string)distribution?["tarball"];
            Integrity = (string)distribution?["integrity"];
            ShaSum = (string)distribution?["shasum"];
        }

        internal PackageManifest Manifest { get; }
        internal string Tarball { get; }
        internal string Integrity { get; }
        internal string ShaSum { get; }
    }

    internal sealed class RegistryPackage
    {
        private readonly Dictionary<string, RegistryVersion> versions;

        internal RegistryPackage(string name, JObject data)
        {
            Name = name;
            if (!(data["versions"] is JObject versionData))
                throw new InvalidDataException($"{name} 的仓库数据缺少 versions。");

            versions = new Dictionary<string, RegistryVersion>(StringComparer.Ordinal);
            foreach (JProperty property in versionData.Properties())
            {
                if (!PackageVersion.IsValid(property.Name) || !(property.Value is JObject version))
                    continue;

                var manifest = new PackageManifest(version);
                if (manifest.Name != name || manifest.Version != property.Name)
                    throw new InvalidDataException($"{name}@{property.Name} 的包名或版本与仓库索引不一致。");

                versions.Add(property.Name, new RegistryVersion(manifest, version["dist"] as JObject));
            }

            Versions = versions.Keys.OrderByDescending(version => version, PackageVersion.Comparer).ToArray();
            string latest = (string)data["dist-tags"]?["latest"];
            Latest = latest != null && versions.ContainsKey(latest) ? latest : Versions.FirstOrDefault();
        }

        internal string Name { get; }
        internal string Latest { get; }
        internal IReadOnlyList<string> Versions { get; }
        internal string DisplayName => GetVersion(Latest)?.Manifest.DisplayName ?? Name;

        internal RegistryVersion GetVersion(string version)
        {
            return version != null && versions.TryGetValue(version, out RegistryVersion result) ? result : null;
        }
    }
}
