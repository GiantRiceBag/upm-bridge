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
        private static readonly string[] Filters = { "全部", "已订阅", "可更新" };

        private readonly Dictionary<string, RegistryPackage> catalog =
            new Dictionary<string, RegistryPackage>(StringComparer.Ordinal);

        private UpmBridgeSettings _settings;
        private Dictionary<string, InstalledPackage> _installed =
            new Dictionary<string, InstalledPackage>(StringComparer.Ordinal);
        private List<string> _visibleNames = new List<string>();
        private CancellationTokenSource _operation;
        private string _selectedName;
        private string _selectedVersion;
        private InstallPlan _pendingPlan;
        private TextField _registryUrl;
        private TextField _scope;
        private Button _save;
        private ToolbarButton _refresh;
        private ToolbarSearchField _search;
        private ToolbarMenu _filterMenu;
        private ListView _list;
        private ScrollView _details;
        private HelpBox _status;
        private int _filter;

        private void OnDisable()
        {
            _operation?.Cancel();
        }

        [MenuItem("Tools/UPM Bridge")]
        private static void Open()
        {
            UpmBridgeWindow window = GetWindow<UpmBridgeWindow>();
            window.titleContent = new GUIContent("UPM Bridge");
            window.minSize = new Vector2(620, 370);
            window.Show();
        }

        /// <summary>
        /// 构建组件目录窗口。
        /// </summary>
        public void CreateGUI()
        {
            rootVisualElement.Clear();
            _settings = UpmBridgeSettings.Load();

            var toolbar = new Toolbar();
            _refresh = new ToolbarButton(RefreshCatalog) { text = "刷新" };
            _filterMenu = new ToolbarMenu { text = Filters[_filter] };
            for (int index = 0; index < Filters.Length; index++)
            {
                int filter = index;
                _filterMenu.menu.AppendAction(Filters[filter], _ => SetFilter(filter),
                    _ => _filter == filter ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            }

            _search = new ToolbarSearchField { tooltip = "搜索包名或显示名称" };
            _search.style.flexGrow = 1;
            _search.RegisterValueChangedCallback(_ => RebuildList());
            toolbar.Add(_refresh);
            toolbar.Add(_filterMenu);
            toolbar.Add(_search);
            rootVisualElement.Add(toolbar);

            var settingsRow = new VisualElement();
            settingsRow.style.flexDirection = FlexDirection.Row;
            settingsRow.style.alignItems = Align.Center;
            settingsRow.style.marginTop = 6;
            settingsRow.style.marginBottom = 6;
            settingsRow.style.marginLeft = 8;
            settingsRow.style.marginRight = 8;
            var registryLabel = new Label("仓库地址");
            registryLabel.style.marginRight = 6;
            _registryUrl = new TextField { value = _settings?.RegistryUrl ?? "" };
            _registryUrl.tooltip = "填写 npm 兼容的 Unity 包仓库地址";
            _registryUrl.style.flexGrow = 1;
            _registryUrl.RegisterValueChangedCallback(_ => UpdateControls());
            _scope = new TextField { value = _settings?.Scope ?? "" };
            _scope.tooltip = "包名前缀，例如 com.example";
            _scope.style.width = 155;
            _scope.RegisterValueChangedCallback(_ => UpdateControls());
            var scopeLabel = new Label("包名前缀");
            scopeLabel.style.marginLeft = 8;
            _save = new Button(SaveRegistry) { text = "保存" };
            settingsRow.Add(registryLabel);
            settingsRow.Add(_registryUrl);
            settingsRow.Add(scopeLabel);
            settingsRow.Add(_scope);
            settingsRow.Add(_save);
            rootVisualElement.Add(settingsRow);

            var split = new TwoPaneSplitView(0, 260, TwoPaneSplitViewOrientation.Horizontal);
            split.style.flexGrow = 1;
            _list = new ListView
            {
                fixedItemHeight = 45,
                selectionType = SelectionType.Single,
                makeItem = MakeRow,
                bindItem = BindRow
            };
            _list.selectionChanged += SelectionChanged;
            _list.style.minWidth = 170;
            _details = new ScrollView();
            _details.style.minWidth = 280;
            _details.contentContainer.style.paddingLeft = 14;
            _details.contentContainer.style.paddingRight = 14;
            _details.contentContainer.style.paddingTop = 9;
            _details.contentContainer.style.paddingBottom = 9;
            split.Add(_list);
            split.Add(_details);
            rootVisualElement.Add(split);

            _status = new HelpBox();
            _status.style.marginLeft = 8;
            _status.style.marginRight = 8;
            _status.style.marginBottom = 6;
            _status.style.display = DisplayStyle.None;
            rootVisualElement.Add(_status);

            try
            {
                _installed = InstalledPackages.Read();
                RebuildList();
            }
            catch (Exception error)
            {
                SetStatus(error.Message, HelpBoxMessageType.Error);
            }
        }

        private void SaveRegistry()
        {
            string scope = _scope.value.Trim();
            if (!RegistryClient.TryParseUrl(_registryUrl.value, out Uri registry) ||
                !PackageManifest.IsValidName(scope))
            {
                SetStatus("请输入有效的仓库地址和包名前缀。", HelpBoxMessageType.Error);
                return;
            }

            try
            {
                _settings = UpmBridgeSettings.LoadOrCreate();
                if (_settings.RegistryUrl != registry.AbsoluteUri || _settings.Scope != scope)
                {
                    _settings.SaveRegistry(registry, scope);
                    catalog.Clear();
                    _pendingPlan = null;
                    RebuildList();
                }

                _registryUrl.SetValueWithoutNotify(registry.AbsoluteUri);
                _scope.SetValueWithoutNotify(scope);
                SetStatus("已保存仓库设置。", HelpBoxMessageType.Info);
            }
            catch (Exception error)
            {
                SetStatus(error.Message, HelpBoxMessageType.Error);
            }

            UpdateControls();
        }

        private void RefreshCatalog()
        {
            if (!RegistryClient.TryParseUrl(_settings?.RegistryUrl, out Uri registry) || !PackageManifest.IsValidName(_settings.Scope))
                return;

            RunOperation(async token =>
            {
                SetStatus("正在查询仓库…", HelpBoxMessageType.Info);
                var client = new RegistryClient(registry, _settings.Scope);
                IReadOnlyList<string> names = await client.ListNamesAsync(token);
                IReadOnlyList<RegistryPackage> packages = await client.ReadCatalogAsync(
                    names.Concat(_settings.Subscriptions.Where(client.IsInScope)), token);
                token.ThrowIfCancellationRequested();

                _installed = InstalledPackages.Read();
                catalog.Clear();
                foreach (RegistryPackage package in packages)
                    catalog.Add(package.Name, package);

                RebuildList();
                SetStatus($"已读取 {catalog.Count} 个包。", HelpBoxMessageType.Info);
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
            _filterMenu.text = Filters[filter];
            RebuildList();
        }

        private void RebuildList()
        {
            string search = _search.value?.Trim() ?? "";
            var names = new HashSet<string>(catalog.Keys, StringComparer.Ordinal);
            if (_settings != null)
                names.UnionWith(_settings.Subscriptions);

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
            var row = new VisualElement { pickingMode = PickingMode.Ignore };
            row.style.justifyContent = Justify.Center;
            row.style.paddingLeft = 6;
            var name = new Label { pickingMode = PickingMode.Ignore };
            name.style.overflow = Overflow.Hidden;
            name.style.textOverflow = TextOverflow.Ellipsis;
            row.Add(name);
            var version = new Label { pickingMode = PickingMode.Ignore };
            version.style.opacity = 0.78f;
            version.style.fontSize = 11;
            row.Add(version);
            return row;
        }

        private void BindRow(VisualElement row, int index)
        {
            string name = _visibleNames[index];
            ((Label)row[0]).text = GetDisplayName(name);
            var state = new List<string>();
            if (_installed.TryGetValue(name, out InstalledPackage installed))
                state.Add(installed.IsEmbedded ? $"已嵌入 {installed.Version}" : $"已安装 {installed.Version}");
            if (IsSubscribed(name))
                state.Add("已订阅");
            if (HasUpdate(name))
                state.Add($"可更新至 {catalog[name].Latest}");

            ((Label)row[1]).text = state.Count > 0 ? string.Join(" · ", state) : name;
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
            if (_selectedName == null)
            {
                string message = _settings == null ? "填写仓库地址和包名前缀，保存后刷新包列表。" : "没有匹配的包。";
                _details.Add(WrappingLabel(message));
                return;
            }

            var title = new Label(GetDisplayName(_selectedName));
            title.style.fontSize = 18;
            title.style.unityFontStyleAndWeight = FontStyle.Bold;
            title.style.marginBottom = 4;
            _details.Add(title);
            _details.Add(new Label(_selectedName));

            if (_pendingPlan != null)
            {
                DrawPlan(_pendingPlan);
                return;
            }

            if (_installed.TryGetValue(_selectedName, out InstalledPackage installed))
                _details.Add(new Label($"当前版本  {installed.Version}"));

            if (!catalog.TryGetValue(_selectedName, out RegistryPackage package) || package.Versions.Count == 0)
            {
                _details.Add(WrappingLabel("仓库中暂未找到可用版本。"));
                return;
            }

            _selectedVersion = package.GetVersion(_selectedVersion) == null ? package.Latest : _selectedVersion;
            var versions = new DropdownField("目标版本", package.Versions.ToList(), _selectedVersion);
            versions.style.marginTop = 10;
            _details.Add(versions);
            var action = new Button(PreviewInstall) { text = "预览安装" };
            action.SetEnabled(installed?.IsEmbedded != true);
            _details.Add(action);

            var versionDetails = new VisualElement();
            _details.Add(versionDetails);
            versions.RegisterValueChangedCallback(change =>
            {
                _selectedVersion = change.newValue;
                DrawVersion(versionDetails, package.GetVersion(_selectedVersion));
            });
            DrawVersion(versionDetails, package.GetVersion(_selectedVersion));
        }

        private void PreviewInstall()
        {
            if (!RegistryClient.TryParseUrl(_settings?.RegistryUrl, out Uri registry))
                return;

            string packageName = _selectedName;
            string version = _selectedVersion;
            RunOperation(async token =>
            {
                SetStatus("正在检查包版本和依赖…", HelpBoxMessageType.Info);
                var client = new RegistryClient(registry, _settings.Scope);
                _installed = InstalledPackages.Read();
                _pendingPlan = await InstallPlan.CreateAsync(packageName, version, client, catalog, _installed,
                    _settings.Subscriptions, token);
                token.ThrowIfCancellationRequested();
                _status.style.display = DisplayStyle.None;
                DrawDetails();
            });
        }

        private void DrawPlan(InstallPlan plan)
        {
            _details.Add(WrappingLabel("变更预览"));
            foreach (PlannedPackage package in plan.Packages)
            {
                string before = package.Previous?.Version ?? "未安装";
                string change = package.NeedsArchive ? $"{before}  →  {package.Version}" : $"{package.Version}（已嵌入）";
                _details.Add(WrappingLabel($"{package.Name}  {change}"));
            }

            if (plan.RemovedEntries.Count > 0)
            {
                _details.Add(WrappingLabel(
                    $"项目清单将移除这些包的旧依赖声明：{string.Join("、", plan.RemovedEntries)}"));
            }

            _details.Add(new Button(ApplyInstall) { text = "应用变更" });
            _details.Add(new Button(() =>
            {
                _pendingPlan = null;
                DrawDetails();
            }) { text = "返回版本" });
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

        private static void DrawVersion(VisualElement container, RegistryVersion version)
        {
            container.Clear();
            if (version == null)
                return;

            PackageManifest manifest = version.Manifest;
            if (!string.IsNullOrWhiteSpace(manifest.Description))
                container.Add(WrappingLabel(manifest.Description));
            if (!string.IsNullOrWhiteSpace(manifest.Unity))
                container.Add(new Label($"最低 Unity 版本  {manifest.Unity}{manifest.UnityRelease}"));
            if (manifest.Dependencies.Count == 0)
                return;

            var heading = new Label("依赖");
            heading.style.unityFontStyleAndWeight = FontStyle.Bold;
            heading.style.marginTop = 10;
            container.Add(heading);
            foreach (var dependency in manifest.Dependencies.OrderBy(item => item.Key, StringComparer.Ordinal))
                container.Add(WrappingLabel($"{dependency.Key}  {dependency.Value}"));
        }

        private static Label WrappingLabel(string text)
        {
            var label = new Label(text);
            label.style.whiteSpace = WhiteSpace.Normal;
            return label;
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
                   ((IComparer<string>)PackageVersion.Comparer).Compare(package.Latest, installed.Version) > 0;
        }

        private void UpdateControls()
        {
            if (this == null || _refresh == null)
                return;

            bool busy = _operation != null;
            _registryUrl.SetEnabled(!busy);
            _scope.SetEnabled(!busy);
            _save.SetEnabled(!busy && RegistryClient.TryParseUrl(_registryUrl.value, out _) &&
                             PackageManifest.IsValidName(_scope.value?.Trim()));
            _refresh.SetEnabled(!busy && RegistryClient.TryParseUrl(_settings?.RegistryUrl, out _) &&
                                PackageManifest.IsValidName(_settings?.Scope));
            _list.SetEnabled(!busy);
            _details.SetEnabled(!busy);
            _filterMenu.SetEnabled(!busy);
            _search.SetEnabled(!busy);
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
