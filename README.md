# UPM Bridge

UPM Bridge 是 Unity 2022.3 及更新版本的 Editor 工具。开发者可以从 npm 兼容的仓库选择版本，将包及同源依赖嵌入项目，随项目 Git 提交交给打包机。

## 安装与配置

在 Unity 的 **Window → Package Manager** 选择 **+ → Add package from git URL**，填入项目要使用的 GitHub 版本。

```text
https://github.com/GiantRiceBag/upm-bridge.git
```

打开 **Tools → UPM Bridge**，填写仓库地址，然后点击 **保存并刷新**。Bridge 通过仓库的 `/-/all` 接口列出所有可用包，并在安装时解析同一仓库中的依赖。

## 安装、更新与回退

1. 在列表中选择包，再选择目标版本。窗口会显示项目安装版本、仓库最新版本及依赖。
2. 点击 **预览安装并订阅**、**预览迁移到项目**、**预览更新** 或 **预览回退**，检查完整的版本变更。
3. 点击 **应用变更**。Bridge 下载并校验所有所需归档，随后把包写入 `Packages/<包名>/`。项目清单里被迁移包的旧同名依赖会被移除。其他来源的依赖由 Unity 按项目配置解析。

Bridge 按 SemVer 将依赖声明中的版本作为最低版本。已有嵌入包满足要求时优先复用，否则从仓库的低版本开始寻找满足依赖的版本。多个组件依赖同一个包时，选中的版本需要满足所有最低要求。窗口选择的目标版本和已单独订阅的嵌入版本按具体版本处理。Unity 包清单继续使用具体版本号，例如 `4.0.1`。

无法满足依赖时，预览会显示引用方和版本。**停止跟踪更新**会取消该包的订阅，并一并取消仅由它使用的依赖订阅。共享依赖保留订阅，项目仍使用磁盘上的嵌入版本。

项目设置保存在 `Assets/Editor/UPMBridge/UPMBridgeSettings.asset`。需要打包机使用这些版本时，将生成的完整包目录（包括 `.meta`）和项目的 `Packages/manifest.json`、`Packages/packages-lock.json` 一起提交。团队可随项目提交设置资产及其 `.meta`，共享订阅列表。

## 本地开发

UnityDevComponents 中的开发目录为 `Assets/Scripts/UPMBridge/`。使用独立 Git 仓库管理，GitHub 仓库根目录是 UPM 包入口。
