# 全量测试套件修复与验证报告（2026-12-04）

> 范围：`Tests/StudioTest/**` 的 11 个测试文件修复；代码基线 `origin/master@fe352bb0`，
> 修复提交 `d8e396d6`，本报告随补充提交入库。
> 结论：全量编译 **0 warning / 0 error**，全量测试 **2774 通过 / 0 失败 / 2 skip**。
> 说明：本报告补写 `d8e396d6` 提交时遗漏的仓库内验证记录（2026-12-04 09:10），
> 数值取自当前代码重新执行的真实编译与测试结果（非追记）。

## 1. 验证命令与结果

### 1.1 全量编译

```
dotnet build TestStudio.slnx -c Debug --no-restore -m:1
→ EXIT=0，已成功生成，0 个警告，0 个错误
```

> 注：`d8e396d6` 提交时实际有 1 个 CS0067（`EmptyViewsCollection.CollectionChanged`
> 事件未使用）——补报告时已改为显式空 add/remove 访问器消除，本报告的 0 warning
> 是消除后的真实结果。

### 1.2 全量测试

```
Tests/StudioTest/bin/Debug/net10.0-windows10.0.19041.0/Test.exe -notrait Category=LiveBrowser -noColor
→ EXIT=0
   Test  Total: 2774, Errors: 0, Failed: 0, Skipped: 2, Not Run: 0, Time: 110.525s
```

- `-notrait Category=LiveBrowser` 是项目 CI 约定（`ci.ps1`）：真机浏览器用例在无 Chromium
  二进制的机器上会挂住整套件，全量模式跳过，单独跑时本地有浏览器仍可执行。
- 不能用 `dotnet test`：.NET 10 + xunit.v3/MTP 下 VSTest target 已被禁用。

## 2. 失败根因分类（修复前 21 条）

| 类别 | 涉及用例 | 根因 | 修复 |
|---|---|---|---|
| 数据根迁移漏改测试 | `PlanModeTests`、`DeploySecurityTests`、`WorkspaceScanHiddenDirTests`（3） | 测试硬编码 `BaseDirectory/TestStudio`，产品已走 `DataRoot.Resolve()`（默认 `%USERPROFILE%\TestStudio`），夹具与产品读的不是同一目录 | 改用 `AppLogFiles.LogsDirectory` / `DataRoot.Resolve()` |
| Prism UIThread 订阅 | `MainWindowViewModelTests`（9） | `syncContext` 挂在 **EventAggregator** 上而非 PubSubEvent；mock EA / 独立 new 事件都没有 UI 上下文，`ThreadOption.UIThread` 订阅抛异常 | STA 线程构造真实 `EventAggregator` 单例，自定义 `EventAggregatorProxy` 转发 `GetEvent<T>()`；补 `Regions`、`Application.Current` mock |
| WPF 测试并发踩踏 | `DevicePropertiesDialogLayoutTests`、`PlcCommConnectionFormTests`、`QuestionNavigatorContractTests`（3） | 共享进程级 `Application.Current`，字典列表不一致（9 vs 12 个），并行互相踩踏；串行后先跑的类创建不完整 Application，后跑类找不到 `HorizontalSplitter` | 新增 `WpfApplication` Collection（`DisableParallelization=true`）+ `WpfTestApp` 统一 12 个字典幂等补全 |
| 契约/常量漂移 | `SteerEffectivenessContractTests`、`IntentLexiconTests`（3） | 源码截取结束标记命中调用点而非定义点；路由组从 27 增到 29、词库 63 增到 65 | 截取边界改到 `private async Task SendStreamingCoreAsync(`；更新常量（新增组均已注册词条） |
| 断言随产品行为过时 | `UnitTest1`（导航/弹窗）、`ElectricalBridgeThreadingTests`（1） | 产品 `Isrunning` 直接 return 不记日志、`Show` 扩展方法落到 `ShowDialog`、`RequestNavigate` 扩展方法、sealed Git 事件、残留 Application | 按现行为更新断言；反射清空残留 `Application.Current` |
| 异步等待窗口不足 | `AlertEngineTests`（1） | webhook 用 `Task.Run` 发送，全量负载下线程池排队，3s 超时偶发 | 等待窗口放宽到 15s |
| 运行方式误判 | `ElectricalApiTests`、`NavigationPerformanceTests` | 前者单跑 17/17 全绿（全量时偶发端口/线程竞争）；后者是 `Category=LiveBrowser` 真机用例，全量本应跳过 | 无需改代码，按 CI 约定运行 |

## 3. 关键判据（可复用的排障经验）

1. **Prism 9 UIThread 订阅**：`syncContext` 在 EventAggregator 上，`GetEvent<T>()` 创建的事件继承它。
   报错 `To use the UIThread option for subscribing...` 时，**不要 mock 事件**——用 STA + DispatcherSynchronizationContext 构造真实 EA。
2. **数据根迁移**：测试里出现硬编码 `BaseDirectory\TestStudio` 且报「目录不存在/键找不到」，先查产品是否已改走 `DataRoot.Resolve()`。
3. **Moq 不能验证扩展方法**：`IRegionManagerExtensions.RequestNavigate`、`IDialogServiceCompatExtensions.Show` 须验证其底层真实接口方法。
4. **WPF 测试并发**：共享 `Application.Current` 的类必须进同一个禁用并行的 Collection，且资源字典要统一、幂等补全（按 Source Uri 判重）。
5. **xunit.v3 命令行**：`Test.exe -class "StudioTest.Xxx" [-parallelMode none] [-notrait Category=LiveBrowser]`；`-help` 无效，用 `--help`。

## 4. 改动文件清单

```
Tests/StudioTest/AlertEngineTests.cs
Tests/StudioTest/DeploySecurityTests.cs
Tests/StudioTest/DevicePropertiesDialogLayoutTests.cs
Tests/StudioTest/ElectricalBridgeThreadingTests.cs
Tests/StudioTest/IntentLexiconTests.cs
Tests/StudioTest/PlanModeTests.cs
Tests/StudioTest/PlcCommConnectionFormTests.cs
Tests/StudioTest/QuestionNavigatorContractTests.cs
Tests/StudioTest/SteerEffectivenessContractTests.cs
Tests/StudioTest/UnitTest1.cs
Tests/StudioTest/WorkspaceScanHiddenDirTests.cs
docs/test-suite-repair-2026-12-04.md   （本报告）
```
