using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace UpmBridge.Editor
{
    internal sealed class RegistryClient
    {
        private const int MetadataConcurrency = 6;

        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        private readonly Uri registry;

        internal RegistryClient(Uri registry)
        {
            this.registry = registry;
        }

        internal static bool TryParseUrl(string text, out Uri registry)
        {
            registry = null;
            if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out Uri address) ||
                (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps) ||
                address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            {
                return false;
            }

            return Uri.TryCreate(address.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute, out registry);
        }

        internal async Task<IReadOnlyList<RegistryPackage>> ReadCatalogAsync(CancellationToken token)
        {
            var endpoint = new Uri(registry, "-/all");
            JObject directory = await GetJsonAsync(endpoint, false, token).ConfigureAwait(false);
            string[] names = directory.Properties()
                .Where(entry => PackageManifest.IsValidName(entry.Name) &&
                                entry.Value is JObject package && (string)package["name"] == entry.Name)
                .Select(entry => entry.Name)
                .ToArray();
            var packages = new List<RegistryPackage>();
            for (int offset = 0; offset < names.Length; offset += MetadataConcurrency)
            {
                Task<RegistryPackage>[] requests = names.Skip(offset).Take(MetadataConcurrency)
                    .Select(name => ReadPackageAsync(name, token))
                    .ToArray();
                RegistryPackage[] results = await Task.WhenAll(requests).ConfigureAwait(false);
                packages.AddRange(results.Where(package => package != null));
            }

            return packages;
        }

        private async Task<RegistryPackage> ReadPackageAsync(string name, CancellationToken token)
        {
            if (!PackageManifest.IsValidName(name))
                throw new ArgumentException($"无效的 Unity 包名（{name}）。", nameof(name));

            JObject data = await GetJsonAsync(new Uri(registry, Uri.EscapeDataString(name)), true, token)
                .ConfigureAwait(false);
            return data == null ? null : new RegistryPackage(name, data);
        }

        internal static async Task DownloadAsync(RegistryVersion version, string destination, CancellationToken token)
        {
            if (!Uri.TryCreate(version.Tarball, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.UserInfo.Length != 0)
            {
                throw new InvalidDataException($"{version.Manifest.Name} 缺少有效的归档下载地址。");
            }

            using (HttpResponseMessage response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                       .ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                using (Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                           FileShare.None, 81920, useAsync: true))
                {
                    await input.CopyToAsync(output, 81920, token).ConfigureAwait(false);
                }
            }
        }

        private static async Task<JObject> GetJsonAsync(Uri uri, bool allowMissing, CancellationToken token)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                request.Headers.Accept.ParseAdd("application/json");
                using (HttpResponseMessage response = await Http.SendAsync(request, token).ConfigureAwait(false))
                {
                    if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                        return null;

                    response.EnsureSuccessStatusCode();
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return JObject.Parse(json);
                }
            }
        }
    }
}
