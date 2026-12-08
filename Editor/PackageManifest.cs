using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace UpmBridge.Editor
{
    internal sealed class PackageManifest
    {
        private static readonly Regex NamePattern = new Regex(
            @"\A[a-z0-9]+(?:[._-][a-z0-9]+)*\z", RegexOptions.CultureInvariant);

        internal PackageManifest(JObject data)
        {
            Name = (string)data["name"];
            Version = (string)data["version"];
            DisplayName = (string)data["displayName"];
            Description = (string)data["description"];
            Unity = (string)data["unity"];
            UnityRelease = (string)data["unityRelease"];
            Dependencies = ReadDependencies(data, Name);
        }

        internal string Name { get; }
        internal string Version { get; }
        internal string DisplayName { get; }
        internal string Description { get; }
        internal string Unity { get; }
        internal string UnityRelease { get; }
        internal IReadOnlyDictionary<string, string> Dependencies { get; }

        internal static bool IsValidName(string name)
        {
            return NamePattern.IsMatch(name ?? "");
        }

        internal static PackageManifest Read(string path)
        {
            return new PackageManifest(JObject.Parse(File.ReadAllText(path)));
        }

        private static Dictionary<string, string> ReadDependencies(JObject data, string name)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (data["dependencies"] is JObject dependencies)
            {
                foreach (JProperty dependency in dependencies.Properties())
                {
                    if (dependency.Value.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)dependency.Value))
                        throw new InvalidDataException($"{name} 的依赖声明无效（{dependency.Name}）。");

                    result.Add(dependency.Name, (string)dependency.Value);
                }
            }
            else if (data["dependencies"] != null && data["dependencies"].Type != JTokenType.Null)
            {
                throw new InvalidDataException($"{name} 的 dependencies 必须是 JSON 对象。");
            }

            return result;
        }
    }
}
