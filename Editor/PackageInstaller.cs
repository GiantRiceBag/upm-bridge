using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace UpmBridge.Editor
{
    internal static class PackageInstaller
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private static bool s_isInstalling;

        internal static async Task ApplyAsync(InstallPlan plan, UpmBridgeSettings settings, Action<string> report,
            CancellationToken token)
        {
            if (s_isInstalling)
                throw new InvalidOperationException("已有包变更正在执行。");

            s_isInstalling = true;
            string workspace = Path.Combine(InstalledPackages.ProjectPath, "Library", "UPMBridge", Guid.NewGuid().ToString("N"));
            bool keepWorkspace = false;
            try
            {
                Directory.CreateDirectory(workspace);
                foreach (PlannedPackage package in plan.Packages.Where(item => item.NeedsArchive))
                {
                    report($"正在下载并校验 {package.Name}@{package.Version}…");
                    string archive = Path.Combine(workspace, package.Name + ".tgz");
                    await RegistryClient.DownloadAsync(package.Target, archive, token);
                    await Task.Run(() => VerifyAndExtract(package, workspace, archive, token), token);
                }

                token.ThrowIfCancellationRequested();
                report("正在更新 Packages 中的包目录…");
                ApplyFiles(plan, settings, workspace, ref keepWorkspace);
            }
            finally
            {
                s_isInstalling = false;
                if (!keepWorkspace && Directory.Exists(workspace))
                {
                    try
                    {
                        Directory.Delete(workspace, true);
                    }
                    catch (Exception cleanupError)
                    {
                        UnityEngine.Debug.LogWarning($"UPM Bridge 暂存区未能清理（{workspace}）。{cleanupError.Message}");
                    }
                }
            }
        }

        private static void VerifyAndExtract(PlannedPackage package, string workspace, string archive, CancellationToken token)
        {
            PackageArchive.Verify(archive, package.Target);
            string stagedPackage = GetStagedPath(workspace, package);
            PackageArchive.Extract(archive, stagedPackage, token);
            PackageManifest manifest = PackageManifest.Read(Path.Combine(stagedPackage, "package.json"));
            if (manifest.Name != package.Name || manifest.Version != package.Version ||
                !InstallPlan.DependenciesMatch(manifest.Dependencies, package.Target.Manifest.Dependencies))
            {
                throw new InvalidDataException($"{package.Name}@{package.Version} 的归档与仓库声明不一致。");
            }
        }

        private static void ApplyFiles(InstallPlan plan, UpmBridgeSettings settings, string workspace, ref bool keepWorkspace)
        {
            plan.Validate(InstalledPackages.Read());
            string manifestBackup = Path.Combine(workspace, "manifest.original.json");
            var backedUp = new List<PlannedPackage>();
            var moved = new List<PlannedPackage>();
            bool manifestChanged = false;
            bool wasSubscribed = settings.Subscriptions.Contains(plan.Name);

            EditorApplication.LockReloadAssemblies();
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                foreach (PlannedPackage package in plan.Packages.Where(item => item.NeedsArchive))
                {
                    if (package.Previous?.IsEmbedded == true)
                    {
                        PhysicalPackageFiles.MoveDirectory(package.Destination, GetBackupPath(workspace, package));
                        backedUp.Add(package);
                    }

                    PhysicalPackageFiles.MoveDirectory(GetStagedPath(workspace, package), package.Destination);
                    moved.Add(package);
                }

                if (plan.RemovedEntries.Count > 0)
                {
                    string newManifest = Path.Combine(workspace, "manifest.updated.json");
                    File.WriteAllText(newManifest, plan.UpdatedManifest, Utf8);
                    File.Replace(newManifest, plan.ManifestPath, manifestBackup);
                    manifestChanged = true;
                }

                settings.SetSubscribed(plan.Name, true);
            }
            catch (Exception applyError)
            {
                try
                {
                    for (int index = moved.Count - 1; index >= 0; index--)
                        PhysicalPackageFiles.MoveDirectory(moved[index].Destination, GetStagedPath(workspace, moved[index]));

                    for (int index = backedUp.Count - 1; index >= 0; index--)
                        PhysicalPackageFiles.MoveDirectory(GetBackupPath(workspace, backedUp[index]), backedUp[index].Destination);

                    if (manifestChanged)
                        File.Replace(manifestBackup, plan.ManifestPath, null);

                    settings.SetSubscribed(plan.Name, wasSubscribed);
                }
                catch (Exception restoreError)
                {
                    keepWorkspace = true;
                    throw new IOException($"安装中断，部分文件无法恢复。备份保存在 {workspace}。",
                        new AggregateException(applyError, restoreError));
                }

                throw;
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
                EditorApplication.UnlockReloadAssemblies();
            }
        }

        private static string GetStagedPath(string workspace, PlannedPackage package)
        {
            return Path.Combine(workspace, package.Name);
        }

        private static string GetBackupPath(string workspace, PlannedPackage package)
        {
            return Path.Combine(workspace, package.Name + ".previous");
        }
    }
}
