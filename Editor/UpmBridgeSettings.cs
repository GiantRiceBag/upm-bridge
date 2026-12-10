using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UpmBridge.Editor
{
    internal sealed class UpmBridgeSettings : ScriptableObject
    {
        internal const string AssetPath = "Assets/Editor/UPMBridge/UPMBridgeSettings.asset";

        [SerializeField] private string _registryUrl = "";
        [SerializeField] private List<string> _subscriptions = new List<string>();

        internal string RegistryUrl => _registryUrl;
        internal IReadOnlyList<string> Subscriptions => _subscriptions;

        internal static UpmBridgeSettings Load()
        {
            return AssetDatabase.LoadAssetAtPath<UpmBridgeSettings>(AssetPath);
        }

        internal static UpmBridgeSettings LoadOrCreate()
        {
            UpmBridgeSettings settings = Load();
            if (settings != null)
                return settings;

            if (!AssetDatabase.IsValidFolder("Assets/Editor"))
                AssetDatabase.CreateFolder("Assets", "Editor");
            if (!AssetDatabase.IsValidFolder("Assets/Editor/UPMBridge"))
                AssetDatabase.CreateFolder("Assets/Editor", "UPMBridge");

            settings = CreateInstance<UpmBridgeSettings>();
            AssetDatabase.CreateAsset(settings, AssetPath);
            return settings;
        }

        internal void SaveRegistry(Uri registry)
        {
            _registryUrl = registry.AbsoluteUri;
            Save();
        }

        internal void SetSubscribed(string packageName, bool subscribed)
        {
            if (subscribed == _subscriptions.Contains(packageName))
                return;

            if (subscribed)
            {
                _subscriptions.Add(packageName);
                _subscriptions.Sort(StringComparer.Ordinal);
            }
            else
            {
                _subscriptions.Remove(packageName);
            }

            Save();
        }

        internal string[] RemoveSubscriptions(ISet<string> candidates)
        {
            string[] removed = _subscriptions.Where(candidates.Contains).ToArray();
            if (removed.Length == 0)
                return removed;

            List<string> previous = _subscriptions;
            _subscriptions = previous.Where(name => !candidates.Contains(name)).ToList();
            try
            {
                Save();
            }
            catch
            {
                _subscriptions = previous;
                EditorUtility.SetDirty(this);
                throw;
            }

            return removed;
        }

        private void Save()
        {
            EditorUtility.SetDirty(this);
            AssetDatabase.SaveAssetIfDirty(this);
        }
    }
}
