using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace UpmBridge.Editor
{
    internal sealed class UpmBridgeSettings : ScriptableObject
    {
        internal const string AssetPath = "Assets/Editor/UPMBridge/UPMBridgeSettings.asset";

        [SerializeField] private string _registryUrl = "";
        [SerializeField] private string _scope = "";
        [SerializeField] private List<string> _subscriptions = new List<string>();

        internal string RegistryUrl => _registryUrl;
        internal string Scope => _scope;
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

        internal void SaveRegistry(Uri registry, string scope)
        {
            _registryUrl = registry.AbsoluteUri;
            _scope = scope;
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

        private void Save()
        {
            EditorUtility.SetDirty(this);
            AssetDatabase.SaveAssetIfDirty(this);
        }
    }
}
