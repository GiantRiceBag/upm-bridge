using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace UpmBridge.Editor
{
    internal sealed class UpmBridgeWindow : EditorWindow
    {
        private const string StyleGuid = "e96d1dbc26aa48dc9c8a88632782fdd5";
        private const float DefaultSidebarWidth = 286f;

        private static readonly Vector2 DefaultWindowSize = new Vector2(1280, 720);
        private static readonly Vector2 MinimumWindowSize = new Vector2(640, 400);
        private static readonly string[] Filters = { "全部", "已订阅", "可更新" };

        private readonly Dictionary<string, RegistryPackage> catalog =
            new Dictionary<string, RegistryPackage>(StringComparer.Ordinal);

        private UpmBridgeSettings _settings;
        private Dictionary<string, InstalledPackage> _installed =
            new Dictionary<string, InstalledPackage>(StringComparer.Ordinal);
        private List<string> _visibleNames = new List<string>();
        private HashSet<string> _subscriptionDependencies = new HashSet<string>(StringComparer.Ordinal);
        private CancellationTokenSource _operation;
        [SerializeField] private string _selectedName;
        private string _selectedVersion;
        private InstallPlan _pendingPlan;
        private TextField _registryUrl;
        private Button _save;
        private Button _cancel;
        private Button _toggleSettings;
        private VisualElement _settingsRow;
        private VisualElement _sidebar;
        private Label _registrySummary;
        private bool _loadedCatalog;
        private Button _refresh;
        private ToolbarSearchField _search;
        private Button[] _filterButtons;
        private Label _searchPlaceholder;
        private ListView _list;
        private ScrollView _details;
        private HelpBox _status;
        [SerializeField] private int _filter;

        private static string LayoutPreferenceKey => "com.ljw.upm-bridge.layout." + Application.dataPath;

        private void OnEnable()
        {
            titleContent = new GUIContent("UPM Bridge");
            minSize = MinimumWindowSize;
        }

        private void OnDisable()
        {
            _operation?.Cancel();

            string preferenceKey = LayoutPreferenceKey;
            Vector2 size = position.size;
            if (!docked && size.x >= MinimumWindowSize.x && size.y >= MinimumWindowSize.y)
            {
                EditorPrefs.SetFloat(preferenceKey + ".width", size.x);
                EditorPrefs.SetFloat(preferenceKey + ".height", size.y);
            }

            float sidebarWidth = _sidebar?.layout.width ?? 0;
            if (sidebarWidth > 0)
                EditorPrefs.SetFloat(preferenceKey + ".sidebarWidth", sidebarWidth);
        }

        [MenuItem("Tools/UPM Bridge")]
        private static void Open()
        {
            if (HasOpenInstances<UpmBridgeWindow>())
            {
                GetWindow<UpmBridgeWindow>();
                return;
            }

            var window = CreateInstance<UpmBridgeWindow>();
            string preferenceKey = LayoutPreferenceKey;
            var savedSize = new Vector2(
                EditorPrefs.GetFloat(preferenceKey + ".width", DefaultWindowSize.x),
                EditorPrefs.GetFloat(preferenceKey + ".height", DefaultWindowSize.y));

            Rect initialPosition = window.position;
            initialPosition.size = Vector2.Max(MinimumWindowSize, savedSize);
            Rect editorBounds = EditorGUIUtility.GetMainWindowPosition();
            if (editorBounds.width > 0f && editorBounds.height > 0f)
            {
                initialPosition.size = Vector2.Max(MinimumWindowSize, Vector2.Min(savedSize, editorBounds.size));
                initialPosition.center = editorBounds.center;
            }

            window.Show();
            // Unity 在显示窗口时恢复自己的布局，随后应用 Bridge 记录的浮动窗口尺寸。
            window.position = initialPosition;
        }

        /// <summary>
        /// 构建组件目录窗口。
        /// </summary>
        public void CreateGUI()
        {
            VisualElement root = rootVisualElement;
            root.Clear();
            root.AddToClassList("bridge");
            root.EnableInClassList("bridge-dark", EditorGUIUtility.isProSkin);
            root.EnableInClassList("bridge-light", !EditorGUIUtility.isProSkin);
            StyleSheet styles = AssetDatabase.LoadAssetAtPath<StyleSheet>(AssetDatabase.GUIDToAssetPath(StyleGuid));
            if (styles != null && !root.styleSheets.Contains(styles))
                root.styleSheets.Add(styles);

            _settings = UpmBridgeSettings.Load();
            var header = Element("bridge-header");
            var title = Element("bridge-identity");
            title.Add(StyledLabel("UPM Bridge", "bridge-title"));
            _registrySummary = StyledLabel("", "bridge-muted");
            title.Add(_registrySummary);
            header.Add(title);
            _toggleSettings = ActionButton("仓库设置", ToggleSettings);
            _refresh = ActionButton("刷新", RefreshCatalog, true);
            _refresh.AddToClassList("bridge-refresh");
            header.Add(_toggleSettings);
            header.Add(_refresh);
            root.Add(header);

            _settingsRow = Element("bridge-settings");
            _settingsRow.style.display = HasRegistrySettings() ? DisplayStyle.None : DisplayStyle.Flex;
            _registryUrl = new TextField("仓库地址") { value = _settings?.RegistryUrl ?? "" };
            _registryUrl.tooltip = "npm 兼容包仓库的 HTTP 或 HTTPS 地址";
            _registryUrl.AddToClassList("bridge-url");
            _registryUrl.RegisterValueChangedCallback(_ => UpdateControls());
            _save = ActionButton("保存并刷新", SaveRegistry);
            _settingsRow.Add(_registryUrl);
            _settingsRow.Add(_save);
            root.Add(_settingsRow);

            float sidebarWidth = EditorPrefs.GetFloat(LayoutPreferenceKey + ".sidebarWidth", DefaultSidebarWidth);
            var split = new TwoPaneSplitView(0, sidebarWidth, TwoPaneSplitViewOrientation.Horizontal);
            split.AddToClassList("bridge-browser");
            _sidebar = Element("bridge-sidebar");
            var tools = Element("bridge-list-tools");
            var searchRow = Element("bridge-search-row");
            _search = new ToolbarSearchField { tooltip = "按包名或显示名称搜索" };
            _search.AddToClassList("bridge-search");
            _searchPlaceholder = StyledLabel("搜索包名", "bridge-search-placeholder");
            _search.RegisterValueChangedCallback(change =>
            {
                _searchPlaceholder.style.display = string.IsNullOrEmpty(change.newValue)
                    ? DisplayStyle.Flex
                    : DisplayStyle.None;
                RebuildList();
            });
            searchRow.Add(_search);
            searchRow.Add(_searchPlaceholder);
            tools.Add(searchRow);

            var filterRow = Element("bridge-filter-row");
            _filterButtons = new Button[Filters.Length];
            for (int index = 0; index < Filters.Length; index++)
            {
                int filter = index;
                Button button = ActionButton(Filters[index], () => SetFilter(filter));
                button.AddToClassList("bridge-filter");
                _filterButtons[index] = button;
                filterRow.Add(button);
            }

            tools.Add(filterRow);
            _sidebar.Add(tools);
            _list = new ListView
            {
                fixedItemHeight = 51,
                selectionType = SelectionType.Single,
                makeItem = MakeRow,
                bindItem = BindRow
            };
            _list.AddToClassList("bridge-list");
            _list.selectionChanged += SelectionChanged;
            _sidebar.Add(_list);

            _details = new ScrollView(ScrollViewMode.Vertical);
            _details.AddToClassList("bridge-details");
            _details.contentContainer.AddToClassList("bridge-details-content");
            split.Add(_sidebar);
            split.Add(_details);
            root.Add(split);

            var footer = Element("bridge-footer");
            _status = new HelpBox();
            _status.AddToClassList("bridge-status");
            _status.style.display = DisplayStyle.None;
            _cancel = ActionButton("取消", () => _operation?.Cancel());
            _cancel.style.display = DisplayStyle.None;
            footer.Add(_status);
            footer.Add(_cancel);
            root.Add(footer);

            try
            {
                _installed = InstalledPackages.Read();
                RebuildList();
                if (!Application.isBatchMode && HasRegistrySettings())
                    root.schedule.Execute(RefreshCatalog);
            }
            catch (Exception error)
            {
                SetStatus(error.Message, HelpBoxMessageType.Error);
            }
        }

        private void ToggleSettings()
        {
            bool show = _settingsRow.style.display == DisplayStyle.None;
            _settingsRow.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            if (show)
                _registryUrl.Focus();
        }

        private void SaveRegistry()
        {
            if (!RegistryClient.TryParseUrl(_registryUrl.value, out Uri registry))
            {
                SetStatus("请输入有效的 HTTP 或 HTTPS 仓库地址。", HelpBoxMessageType.Error);
                return;
            }

            try
            {
                _settings = UpmBridgeSettings.LoadOrCreate();
                if (_settings.RegistryUrl != registry.AbsoluteUri)
                {
                    _settings.SaveRegistry(registry);
                    catalog.Clear();
                    _loadedCatalog = false;
                    _pendingPlan = null;
                    RebuildList();
                }

                _registryUrl.SetValueWithoutNotify(registry.AbsoluteUri);
                _settingsRow.style.display = DisplayStyle.None;
                RefreshCatalog();
            }
            catch (Exception error)
            {
                SetStatus(error.Message, HelpBoxMessageType.Error);
            }

            UpdateControls();
        }

        private void RefreshCatalog()
        {
            if (!RegistryClient.TryParseUrl(_settings?.RegistryUrl, out Uri registry))
                return;

            RunOperation(async token =>
            {
                SetStatus("正在查询仓库…", HelpBoxMessageType.Info);
                var client = new RegistryClient(registry);
                IReadOnlyList<RegistryPackage> packages = await client.ReadCatalogAsync(token);
                token.ThrowIfCancellationRequested();

                _installed = InstalledPackages.Read();
                catalog.Clear();
                foreach (RegistryPackage package in packages)
                    catalog.Add(package.Name, package);

                _loadedCatalog = true;
                _pendingPlan = null;
                RebuildList();
                _status.style.display = DisplayStyle.None;
            });
        }

        private async void RunOperation(Func<CancellationToken, Task> execute)
        {
            if (_operation != null)
                return;

            using (var cancellation = new CancellationTokenSource())
            {
                _operation = cancellation;
                UpdateControls();
                try
                {
                    await execute(cancellation.Token);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    SetStatus("操作已取消。", HelpBoxMessageType.Info);
                }
                catch (Exception error)
                {
                    SetStatus(error.Message, HelpBoxMessageType.Error);
                }
                finally
                {
                    _operation = null;
                    UpdateControls();
                }
            }
        }

        private void SetFilter(int filter)
        {
            _filter = filter;
            RebuildList();
        }

        private void RebuildList()
        {
            string search = _search.value?.Trim() ?? "";
            IReadOnlyList<string> subscriptions = _settings?.Subscriptions ?? Array.Empty<string>();
            _subscriptionDependencies = InstalledPackages.FindSubscriptionDependencies(subscriptions, _installed);
            var names = new HashSet<string>(catalog.Keys, StringComparer.Ordinal);
            names.UnionWith(subscriptions);

            _visibleNames = names.Where(name => MatchesFilter(name, search))
                .OrderBy(GetDisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(name => name, StringComparer.Ordinal)
                .ToList();
            _list.itemsSource = _visibleNames;
            int selectedIndex = _visibleNames.IndexOf(_selectedName);
            if (selectedIndex < 0 && _visibleNames.Count > 0)
                selectedIndex = 0;

            _list.SetSelectionWithoutNotify(selectedIndex < 0 ? Array.Empty<int>() : new[] { selectedIndex });
            SelectPackage(selectedIndex < 0 ? null : _visibleNames[selectedIndex]);
            _list.RefreshItems();
            for (int index = 0; index < _filterButtons.Length; index++)
                _filterButtons[index].EnableInClassList("bridge-filter-active", index == _filter);

            _registrySummary.text = HasRegistrySettings()
                ? new Uri(_settings.RegistryUrl).Authority + (_loadedCatalog ? $"  ·  {catalog.Count} 个包" : "")
                : "配置包仓库以开始";
            _registrySummary.tooltip = _settings?.RegistryUrl;
            DrawDetails();
            UpdateControls();
        }

        private bool MatchesFilter(string name, string search)
        {
            if (_filter == 1 && !IsSubscribed(name))
                return false;
            if (_filter == 2 && !HasUpdate(name))
                return false;

            return name.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   GetDisplayName(name).IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static VisualElement MakeRow()
        {
            var row = Element("bridge-package-row");
            row.pickingMode = PickingMode.Ignore;
            var heading = Element("bridge-row-heading");
            heading.pickingMode = PickingMode.Ignore;
            heading.Add(StyledLabel("", "bridge-row-name"));
            Label subscription = StyledLabel("", "bridge-subscription-badge");
            subscription.AddToClassList("bridge-row-subscription");
            heading.Add(subscription);
            row.Add(heading);

            var metadata = Element("bridge-row-metadata");
            metadata.pickingMode = PickingMode.Ignore;
            metadata.Add(StyledLabel("", "bridge-row-meta"));
            metadata.Add(StyledLabel("", "bridge-row-update"));
            row.Add(metadata);
            return row;
        }

        private void BindRow(VisualElement row, int index)
        {
            string name = _visibleNames[index];
            row.Q<Label>(className: "bridge-row-name").text = GetDisplayName(name);
            string metadata = name;
            if (_installed.TryGetValue(name, out InstalledPackage installed))
                metadata = installed.IsEmbedded ? $"已嵌入 {installed.Version}" : $"已安装 {installed.Version}";
            row.Q<Label>(className: "bridge-row-meta").text = metadata;

            Label update = row.Q<Label>(className: "bridge-row-update");
            bool hasUpdate = HasUpdate(name);
            update.text = hasUpdate ? $"· 可更新至 {catalog[name].Latest}" : "";
            update.style.display = hasUpdate ? DisplayStyle.Flex : DisplayStyle.None;
            bool isSubscribed = IsSubscribed(name);
            bool isDependency = _subscriptionDependencies.Contains(name);
            SetSubscriptionBadge(row.Q<Label>(className: "bridge-row-subscription"), isSubscribed, isDependency);
            row.EnableInClassList("bridge-row-subscribed", isSubscribed);
            row.EnableInClassList("bridge-row-dependency", isDependency);
            row.tooltip = name;
        }

        private void SelectionChanged(IEnumerable<object> selection)
        {
            SelectPackage(selection.OfType<string>().FirstOrDefault());
            DrawDetails();
        }

        private void SelectPackage(string name)
        {
            if (_selectedName != name)
            {
                _selectedVersion = null;
                _pendingPlan = null;
            }

            _selectedName = name;
        }

        private void DrawDetails()
        {
            _details.Clear();
            _details.scrollOffset = Vector2.zero;
            if (_selectedName == null)
            {
                _details.Add(StyledLabel(GetEmptyMessage(), "bridge-empty"));
                return;
            }

            _details.Add(StyledLabel(GetDisplayName(_selectedName), "bridge-package-title"));
            _details.Add(StyledLabel(_selectedName, "bridge-package-id"));
            if (_pendingPlan != null)
            {
                DrawPlan(_pendingPlan);
                return;
            }

            _installed.TryGetValue(_selectedName, out InstalledPackage installed);
            catalog.TryGetValue(_selectedName, out RegistryPackage package);
            var summary = Element("bridge-version-summary");
            summary.Add(VersionStat(installed?.IsEmbedded == true ? "项目嵌入" : "项目安装",
                installed?.Version ?? "未安装"));
            summary.Add(VersionStat("仓库最新", package?.Latest ?? "—"));
            bool isSubscribed = IsSubscribed(_selectedName);
            Label subscription = StyledLabel("", "bridge-subscription-badge");
            SetSubscriptionBadge(subscription, isSubscribed, _subscriptionDependencies.Contains(_selectedName));
            summary.Add(subscription);
            _details.Add(summary);

            if (package == null || package.Versions.Count == 0)
            {
                _details.Add(StyledLabel("仓库中暂未找到可用版本。", "bridge-empty"));
                if (isSubscribed)
                    _details.Add(ActionButton("停止跟踪更新", Unsubscribe));

                return;
            }

            _selectedVersion = package.GetVersion(_selectedVersion) == null ? package.Latest : _selectedVersion;
            var versions = new DropdownField("目标版本", package.Versions.ToList(), _selectedVersion);
            versions.AddToClassList("bridge-version-picker");
            _details.Add(versions);
            var actions = Element("bridge-actions");
            var primary = ActionButton("", PreviewInstall, true);
            actions.Add(primary);
            if (isSubscribed)
                actions.Add(ActionButton("停止跟踪更新", Unsubscribe));
            _details.Add(actions);

            var versionDetails = Element("bridge-version-details");
            _details.Add(versionDetails);
            versions.RegisterValueChangedCallback(change =>
            {
                _selectedVersion = change.newValue;
                UpdateVersionAction(primary, installed);
                DrawVersion(versionDetails, package.GetVersion(_selectedVersion));
            });
            UpdateVersionAction(primary, installed);
            DrawVersion(versionDetails, package.GetVersion(_selectedVersion));
        }

        private string GetEmptyMessage()
        {
            if (!HasRegistrySettings())
                return "填写仓库地址以浏览可用包。";
            if (!_loadedCatalog)
                return "刷新以读取包目录。";
            if (!string.IsNullOrWhiteSpace(_search.value))
                return "没有匹配的包。";
            if (_filter == 1)
                return "选择一个包和版本，即可订阅。";
            if (_filter == 2)
                return "当前没有可更新的包。";

            return "仓库中没有可用的包。";
        }

        private void UpdateVersionAction(Button primary, InstalledPackage installed)
        {
            if (installed?.IsEmbedded != true)
            {
                primary.text = installed == null ? "预览安装并订阅" : "预览迁移到项目";
                return;
            }

            bool subscribed = IsSubscribed(_selectedName);
            bool atTarget = installed.Version == _selectedVersion;
            primary.SetEnabled(!atTarget || !subscribed);
            if (atTarget)
                primary.text = subscribed ? "已订阅此包" : "预览订阅";
            else
                primary.text = PackageVersion.Comparer.Compare(_selectedVersion, installed.Version) < 0
                    ? "预览回退"
                    : "预览更新";
        }

        private void Unsubscribe()
        {
            try
            {
                string name = _selectedName;
                _installed = InstalledPackages.Read();
                HashSet<string> candidates = InstalledPackages.FindUnsubscriptionCandidates(name, _installed);
                string[] removed = _settings.RemoveSubscriptions(candidates);
                _pendingPlan = null;
                RebuildList();

                string[] dependencies = removed.Where(package => package != name).ToArray();
                string message = $"{name} 已停止跟踪更新。";
                if (dependencies.Length > 0)
                    message += $"同时取消订阅 {string.Join("、", dependencies)}。";

                SetStatus(message, HelpBoxMessageType.Info);
            }
            catch (Exception error)
            {
                SetStatus(error.Message, HelpBoxMessageType.Error);
            }
        }

        private void PreviewInstall()
        {
            try
            {
                _installed = InstalledPackages.Read();
                _pendingPlan = InstallPlan.Create(_selectedName, _selectedVersion, catalog, _installed,
                    _settings.Subscriptions);
                _status.style.display = DisplayStyle.None;
                DrawDetails();
            }
            catch (Exception error)
            {
                SetStatus(error.Message, HelpBoxMessageType.Error);
            }
        }

        private void DrawPlan(InstallPlan plan)
        {
            _details.Add(StyledLabel("变更预览", "bridge-section-heading"));
            foreach (PlannedPackage package in plan.Packages)
            {
                string before = package.Previous?.Version ?? "未安装";
                string change = package.NeedsArchive ? $"{before}  →  {package.Version}" : $"{package.Version}（已嵌入）";
                _details.Add(InfoRow(package.Name, change));
            }

            if (plan.RemovedEntries.Count > 0)
            {
                _details.Add(new HelpBox(
                    $"迁移后将从项目清单移除旧的同名声明：{string.Join("、", plan.RemovedEntries)}",
                    HelpBoxMessageType.Info));
            }

            var embedded = new HashSet<string>(plan.Packages.Select(package => package.Name), StringComparer.Ordinal);
            string[] external = plan.Packages.SelectMany(package => package.Dependencies)
                .Where(dependency => !embedded.Contains(dependency.Key))
                .Select(dependency => $"{dependency.Key}@{dependency.Value}")
                .Distinct().OrderBy(item => item, StringComparer.Ordinal).ToArray();
            if (external.Length > 0)
                _details.Add(StyledLabel($"由 Unity 解析的依赖  {string.Join("、", external)}", "bridge-note"));

            var actions = Element("bridge-actions");
            actions.Add(ActionButton("应用变更", ApplyInstall, true));
            actions.Add(ActionButton("返回版本", () =>
            {
                _pendingPlan = null;
                DrawDetails();
            }));
            _details.Add(actions);
        }

        private void ApplyInstall()
        {
            InstallPlan plan = _pendingPlan;
            if (plan == null)
                return;

            RunOperation(async token =>
            {
                await PackageInstaller.ApplyAsync(plan, _settings, message => SetStatus(message, HelpBoxMessageType.Info), token);
                _pendingPlan = null;
                _installed = InstalledPackages.Read();
                RebuildList();
                SetStatus("已写入 Packages，Unity 正在解析项目依赖。", HelpBoxMessageType.Info);
                UnityEditor.PackageManager.Client.Resolve();
                AssetDatabase.Refresh();
            });
        }

        private void DrawVersion(VisualElement container, RegistryVersion version)
        {
            container.Clear();
            if (version == null)
                return;

            PackageManifest manifest = version.Manifest;
            if (!string.IsNullOrWhiteSpace(manifest.Description))
                container.Add(StyledLabel(manifest.Description, "bridge-description"));
            if (!string.IsNullOrWhiteSpace(manifest.Unity))
            {
                string minimum = string.IsNullOrWhiteSpace(manifest.UnityRelease)
                    ? manifest.Unity
                    : $"{manifest.Unity}.{manifest.UnityRelease}";
                container.Add(InfoRow("最低 Unity 版本", minimum));
            }
            if (manifest.Dependencies.Count == 0)
                return;

            container.Add(StyledLabel("依赖", "bridge-section-heading"));
            foreach (var dependency in manifest.Dependencies.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                string requirement = catalog.ContainsKey(dependency.Key)
                    ? PackageVersion.MinimumLabel(dependency.Value)
                    : dependency.Value;
                container.Add(InfoRow(dependency.Key, requirement));
            }
        }

        private static VisualElement VersionStat(string caption, string value)
        {
            var stat = Element("bridge-stat");
            stat.Add(StyledLabel(caption, "bridge-muted"));
            stat.Add(StyledLabel(value, "bridge-stat-value"));
            return stat;
        }

        private static VisualElement InfoRow(string label, string value)
        {
            var row = Element("bridge-info-row");
            row.Add(StyledLabel(label, "bridge-info-name"));
            row.Add(StyledLabel(value, "bridge-info-value"));
            return row;
        }

        private static VisualElement Element(string className)
        {
            var element = new VisualElement();
            element.AddToClassList(className);
            return element;
        }

        private static Label StyledLabel(string text, string className)
        {
            var label = new Label(text) { pickingMode = PickingMode.Ignore };
            label.AddToClassList(className);
            return label;
        }

        private static void SetSubscriptionBadge(Label badge, bool isSubscribed, bool isDependency)
        {
            string status = "未订阅";
            if (isSubscribed)
                status = "已订阅";
            else if (isDependency)
                status = "依赖项";

            badge.text = status;
            badge.EnableInClassList("bridge-subscription-badge--active", isSubscribed);
            badge.EnableInClassList("bridge-subscription-badge--dependency", isDependency);
        }

        private static Button ActionButton(string text, Action action, bool primary = false)
        {
            var button = new Button(action) { text = text };
            button.AddToClassList("bridge-button");
            if (primary)
                button.AddToClassList("bridge-primary");

            return button;
        }

        private string GetDisplayName(string name)
        {
            return catalog.TryGetValue(name, out RegistryPackage package) ? package.DisplayName : name;
        }

        private bool IsSubscribed(string name)
        {
            return _settings != null && _settings.Subscriptions.Contains(name);
        }

        private bool HasUpdate(string name)
        {
            return _installed.TryGetValue(name, out InstalledPackage installed) &&
                   catalog.TryGetValue(name, out RegistryPackage package) && package.Latest != null &&
                   PackageVersion.Comparer.Compare(package.Latest, installed.Version) > 0;
        }

        private bool HasRegistrySettings()
        {
            return RegistryClient.TryParseUrl(_settings?.RegistryUrl, out _);
        }

        private void UpdateControls()
        {
            if (this == null || _refresh == null)
                return;

            bool busy = _operation != null;
            _toggleSettings.SetEnabled(!busy);
            _registryUrl.SetEnabled(!busy);
            _save.SetEnabled(!busy && RegistryClient.TryParseUrl(_registryUrl.value, out _));
            _refresh.SetEnabled(!busy && HasRegistrySettings());
            _list.parent.SetEnabled(!busy);
            _details.SetEnabled(!busy);
            _cancel.style.display = busy ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void SetStatus(string message, HelpBoxMessageType type)
        {
            if (this == null || _status == null)
                return;

            _status.messageType = type;
            _status.text = message;
            _status.style.display = DisplayStyle.Flex;
        }
    }
}
