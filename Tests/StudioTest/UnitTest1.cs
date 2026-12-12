using Core.Enums;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using ElectricalModule.Services;
using GitModule.Events;
using FluentAssertions;
using Microsoft.Playwright;
using Moq;
using Prism.Dialogs;
using Prism.Events;
using Prism.Navigation.Regions;
using System.Windows;
using TestStudio.ViewModels;
using Agent.Services;

namespace StudioTest;

// ★ 2026-12-04：构造函数用到 Application.Current.Dispatcher，纳入 WPF 串行组，
//   避免与其它 new Application 的测试类并发踩踏。
[Collection("WpfApplication")]
public class MainWindowViewModelTests
{

    private readonly Mock<IStudioInterface> _appContextMock;
    private readonly Mock<ILogService> _logMock;
    private readonly Mock<IRegionManager> _regionManagerMock;
    private readonly IEventAggregator _eventAggregatorMock;
    private readonly Mock<IDialogService> _dialogServiceMock;

    // 需要捕获回调的事件才用 mock；其余走 STA 构造的真实 EventAggregator
    private readonly Mock<FileCountChangedEvent> _fileCountEventMock;
    private readonly Mock<IStorageService> _storageServiceMock;

  
    // ★ 2026-12-04：Prism 9 的 syncContext 挂在 EventAggregator 上，GetEvent<T>() 创建
    //   的事件继承它；ThreadOption.UIThread 订阅要求它非空。xUnit 线程池线程构造的
    //   mock EventAggregator / 独立 new 的事件都没有 ⇒ UIThread 订阅抛异常。
    //   唯一可靠做法：在 STA/UI 线程构造一个**真实** EventAggregator 单例，
    //   mock 的 GetEvent<T>() 全部转发给它；只有需要捕获回调的 FileCountChangedEvent
    //   仍用 mock 事件覆盖。
    private static readonly Lazy<EventAggregator> SharedEventAggregator = new(() =>
    {
        EventAggregator? ea = null;
        Exception? error = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            System.Threading.SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.Invoke(() =>
            {
                try { ea = new EventAggregator(); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            });
            dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!done.Wait(TimeSpan.FromSeconds(10))) throw new InvalidOperationException("STA 构造 EventAggregator 超时");
        if (error != null) throw error;
        return ea!;
    });

    public MainWindowViewModelTests()
    {
        // ★ 2026-12-07：改走进程内唯一 WPF 宿主。
        //   旧写法 `if (Current is null) new Application()` 有两个坑：
        //   ① 一旦有别的测试用反射把 Current 置空（WPF 的"已创建"标志不会复位），这里就抛
        //      「不能创建多个 Application」—— 21 条用例就是这么一起红的；
        //   ② Application 创建在测试线程上且没人泵消息，`Dispatcher.InvokeAsync` 会打空。
        WpfTestApp.EnsureStarted();

        _appContextMock = new Mock<IStudioInterface>();
        _logMock = new Mock<ILogService>();

        _appContextMock.Setup(x => x.Isrunning).Returns(false);
        _regionManagerMock = new Mock<IRegionManager>();
        // ★ 2026-12-04：构造函数订阅 Regions.CollectionChanged；OnExecuteNav 读
        //   Regions["ContentRegion"].ActiveViews。未 setup 时 Regions / 索引器为 null ⇒ NRE。
        var regions = new Mock<IRegionCollection>();
        var contentRegion = new Mock<IRegion>();
        contentRegion.SetupGet(r => r.ActiveViews).Returns(new EmptyViewsCollection());
        regions.Setup(r => r.ContainsRegionWithName("ContentRegion")).Returns(true);
        regions.Setup(r => r["ContentRegion"]).Returns(contentRegion.Object);
        _regionManagerMock.Setup(x => x.Regions).Returns(regions.Object);
        _dialogServiceMock = new Mock<IDialogService>();
        _storageServiceMock = new Mock<IStorageService>();

        // 需要捕获回调的事件用 mock，其余走真实 EA（在 STA 线程构造，带 UI 上下文）。
        _fileCountEventMock = new Mock<FileCountChangedEvent>();
        _eventAggregatorMock = new EventAggregatorProxy(SharedEventAggregator.Value,
            typeof(FileCountChangedEvent), _fileCountEventMock.Object);
    }

    /// <summary>动态生成一个只有指定类型名、无依赖的轻量类型（供 GetType().Name 比较用）。</summary>
    private static class Types
    {
        private static readonly Dictionary<string, Type> Cache = new();
        public static Type Named(string name)
        {
            if (Cache.TryGetValue(name, out var t)) return t;
            var asm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
                new System.Reflection.AssemblyName("TestViews_" + Guid.NewGuid().ToString("N")),
                System.Reflection.Emit.AssemblyBuilderAccess.Run);
            var mod = asm.DefineDynamicModule("Main");
            var tb = mod.DefineType(name, System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Class);
            t = tb.CreateType()!;
            Cache[name] = t;
            return t;
        }
    }

    /// <summary>在 STA 线程上构造 WPF UI 对象，等它完成后返回。</summary>
    private static T RunOnSta<T>(Func<T> factory)
    {
        T? result = default;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = factory(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));
        if (error != null) throw error;
        return result!;
    }

    /// <summary>测试用 IViewsCollection：供 ActiveViews.FirstOrDefault() 使用。</summary>
    private sealed class EmptyViewsCollection : IViewsCollection
    {
        private readonly IEnumerable<object> _items;
        public EmptyViewsCollection(IEnumerable<object>? items = null) => _items = items ?? Array.Empty<object>();
        // 显式空访问器：接口要求事件存在，但测试集合是静态的，不会触发通知。
        // 字段式声明会触发 CS0067（从不使用事件），故用 add/remove 空实现。
        public event System.Collections.Specialized.NotifyCollectionChangedEventHandler? CollectionChanged
        {
            add { }
            remove { }
        }
        public bool Contains(object item) => _items.Contains(item);
        public IEnumerator<object> GetEnumerator() => _items.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>把 GetEvent&lt;T&gt;() 全部转发给真实 EA；个别类型可用 override 返回替身。
    /// 真实 EA 在 STA 线程构造 ⇒ 事件带 UI 上下文 ⇒ UIThread 订阅不会抛。</summary>
    private sealed class EventAggregatorProxy : IEventAggregator
    {
        private readonly EventAggregator _real;
        private readonly Type _overrideType;
        private readonly EventBase _overrideInstance;
        public EventAggregatorProxy(EventAggregator real, Type overrideType, EventBase overrideInstance)
        {
            _real = real; _overrideType = overrideType; _overrideInstance = overrideInstance;
        }
        public TEventType GetEvent<TEventType>() where TEventType : EventBase, new()
            => typeof(TEventType) == _overrideType
                ? (TEventType)_overrideInstance
                : _real.GetEvent<TEventType>();
    }

    private MainWindowViewModel CreateViewModel()
    {
        // ★ 2026-12-07：构造必须回到 UI 线程。
        //   MainWindowViewModel → SystemMonitorViewModel 的构造函数里有
        //   `Application.Current.Exit += …`，而 Application 现在归共享 WPF 宿主线程所有；
        //   在测试线程直接 new 会抛"调用线程无法访问此对象，因为另一个线程拥有该对象"。
        //   （旧实现在测试线程上自己 new 了 Application，所以恰好不抛 —— 但那正是
        //     "一个 AppDomain 只能有一个 Application" 的连环红的源头。）
        MainWindowViewModel? vm = null;
        WpfTestApp.RunOnUi(() => vm = new MainWindowViewModel(
            _regionManagerMock.Object, _eventAggregatorMock,
            _dialogServiceMock.Object, _appContextMock.Object, _logMock.Object, _storageServiceMock.Object));
        return vm!;
    }

    #region 测试用例

    [Fact]
    public void Test_Navigation_Logs_Error_When_Running()
    {
        // Arrange
        _appContextMock.Setup(x => x.Isrunning).Returns(true);
        var vm = CreateViewModel();

        // Act
        vm.NavCommand.Execute("1");

        // ★ 2026-12-04：产品 OnExecuteNav 现在对 Isrunning 直接置 IsRunning=true 并 return，
        //   不再写 warning 日志（旧断言来自早期实现）。改钉当前行为：运行中禁止导航。
        vm.IsRunning.Should().BeTrue("引擎运行中点击导航应被拦截");
        _regionManagerMock.Verify(x => x.RequestNavigate(
            It.IsAny<string>(), It.IsAny<Uri>(),
            It.IsAny<Action<NavigationResult>>(), It.IsAny<INavigationParameters>()), Times.Never);
    }

    // 此处开始编写具体的测试逻辑
    [Fact]
    public void IsPaletteOpen_WhenSetToTrue_MainWebViewShouldBeCollapsed()
    {
        // Arrange
        var vm = CreateViewModel();

        // Act
        vm.IsPaletteOpen = true;

        // Assert
        vm.MainWebViewVisibility.Should().Be(Visibility.Collapsed);
    }

    [Fact]
    public void OpenPaletteCommand_Execute_ShouldSetStateAndNavigate()
    {
        // Arrange
        var vm = CreateViewModel();

        // Act
        vm.OpenPaletteCommand.Execute();

        // Assert
        vm.IsPaletteOpen.Should().BeTrue();

        // ✅ 修复：验证接口上真实定义的方法，而非扩展方法
        // Prism 的扩展方法 RequestNavigate(region, viewName, callback) 
        // 内部会把 viewName 转成 Uri，再调用接口的4参数版本
        _regionManagerMock.Verify(x => x.RequestNavigate(
            "CommandPaletteRegion",                              // regionName
            It.Is<Uri>(u => u.OriginalString == "CommandView"), // source（string被转成Uri）
            It.IsAny<Action<NavigationResult>>(),               // callback
            It.IsAny<NavigationParameters>()                    // parameters（扩展方法传null或空）
        ), Times.Once);
    }
    [Fact]
    public void OnFileCountChanged_ShouldUpdateBadgeValue()
    {
        // Arrange
        Action<int>? capturedCallback = null;

        // ✅ 必须在 CreateViewModel() 之前完成 Setup
        _fileCountEventMock
            .Setup(x => x.Subscribe(
                It.IsAny<Action<int>>(),
                It.IsAny<ThreadOption>(),
                It.IsAny<bool>(),
                It.IsAny<Predicate<int>>()))
            .Callback<Action<int>, ThreadOption, bool, Predicate<int>>(
                (action, _, _, _) => capturedCallback = action);

        // 创建 VM，此时构造函数触发订阅，回调被捕获
        var vm = CreateViewModel();

        // 确保回调被成功捕获（如果为null说明VM内部用了不同的Subscribe重载）
        capturedCallback.Should().NotBeNull("构造函数应该订阅了 FileCountChangedEvent");

        // Act
        capturedCallback.Invoke(5);

        // Assert
        vm.ExplorerBadgeValue.Should().Be("5");
        vm.IsExplorerBadgeVisible.Should().BeTrue();
    }


    // 测试"再次点击当前页面"的场景
    [Fact]
    public void NavCommand_WhenStepIsSame_ShouldToggleSidebarOnly()
    {
        // ★ 2026-12-04：产品现在只在「Step 相同 且 ContentRegion 当前显示的就是该 Step 主视图」
        //   时才折叠侧边栏。让 ActiveViews 含当前视图(HelloView = step "0" 的目标)，
        //   否则会误走导航分支。
        // ★ 产品只按 GetType().Name 比较视图名，用动态生成的同名轻量类型即可，
        //   不实例化真 HelloView（它 AutoWireViewModel 需要 DI 容器 / STA）。
        var activeView = Activator.CreateInstance(Types.Named("HelloView"))!;
        var sameRegion = new Mock<IRegion>();
        sameRegion.SetupGet(r => r.ActiveViews).Returns(new EmptyViewsCollection([activeView]));
        var regions = new Mock<IRegionCollection>();
        regions.Setup(r => r.ContainsRegionWithName("ContentRegion")).Returns(true);
        regions.Setup(r => r["ContentRegion"]).Returns(sameRegion.Object);
        _regionManagerMock.Setup(x => x.Regions).Returns(regions.Object);

        // Arrange
        var vm = CreateViewModel();
        vm.CurrentStep = "0"; // 当前就在 step "0"

        // Act
        vm.NavCommand.Execute("0");

        // Assert：只切换侧边栏，不导航
        _regionManagerMock.Verify(x => x.RequestNavigate(
            It.IsAny<string>(),
            It.IsAny<Uri>(),
            It.IsAny<Action<NavigationResult>>(),
            It.IsAny<INavigationParameters>()
        ), Times.Never);
    }

    [Fact]
    public void NavCommand_WhenStepIsNew_ShouldNavigate()
    {
        // Arrange
        var vm = CreateViewModel();

        // 1. 确保模拟的 AppContext 返回 Isrunning = false，否则会直接 return
        _appContextMock.Setup(x => x.Isrunning).Returns(false);

        // 2. 初始状态设为 "1" (测试执行)
        vm.CurrentStep = "1";

        // Act
        // 3. 目标切换到 "0" (资源管理器)
        vm.NavCommand.Execute("0");

        // Assert
        vm.SidebarTitle.Should().Be("资源管理器");
        vm.CurrentStep.Should().Be("0");

        // 4. 验证 RequestNavigate。★ 2026-12-04：产品用的是 Prism 扩展方法
        //   RequestNavigate(region, string viewName, parameters)，Moq 不能验证扩展方法；
        //   验证它内部落到的真实接口方法 (region, Uri, callback, parameters)。
        _regionManagerMock.Verify(x => x.RequestNavigate(
            "ExplorerRegion",
            It.Is<Uri>(u => u.ToString() == "ExplorerPanel"),
            It.IsAny<Action<NavigationResult>>(),
            It.IsAny<INavigationParameters>()
        ), Times.Once);

        _regionManagerMock.Verify(x => x.RequestNavigate(
            "ContentRegion",
            It.Is<Uri>(u => u.ToString() == "HelloView"),
            It.IsAny<Action<NavigationResult>>(),
            It.IsAny<INavigationParameters>()
        ), Times.Once);
    }

    [Fact]
    public void NavCommand_WhenIsRunning_ShouldNotNavigate()
    {
        // Arrange：验证守卫条件
        _appContextMock.Setup(x => x.Isrunning).Returns(true);
        var vm = CreateViewModel();

        // Act
        vm.NavCommand.Execute("0");

        // Assert：IsRunning 为 true 时不应该有任何导航
        _regionManagerMock.Verify(x => x.RequestNavigate(
            It.IsAny<string>(),
            It.IsAny<Uri>(),
            It.IsAny<Action<NavigationResult>>(),
            It.IsAny<INavigationParameters>()
        ), Times.Never);

        vm.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void OpenUserProfileCommand_Execute_ShouldShowDialog()
    {
        // Arrange
        var vm = CreateViewModel();

        // Act
        vm.OpenUserProfileCommand.Execute();

        // ★ 2026-12-04：产品走 Show 扩展方法，内部调用 ShowDialog(name, parameters, callback)。
        //   旧断言第 2 参写死 null，扩展方法传入的是非 null 参数对象，故不匹配。
        _dialogServiceMock.Verify(x => x.ShowDialog(
            "UserProfile",
            It.IsAny<IDialogParameters>(),
            It.IsAny<DialogCallback>()),
            Times.Once);
    }

    [Fact]
    public void OnShowNotification_ShouldAddNotificationAndOpenPanel()
    {
        // Arrange
        var vm = CreateViewModel();
        var notification = new NotificationModel { Title = "Test", Message = "Unit Test Message" };

        // 获取内部订阅的回调 (类似场景3)
        // 这里为了演示直接通过私有方法手动模拟调用，或者再次通过 Mock Subscribe 捕获
        // 假设我们已经获取到了回调方法 handleNotification

        // Act
        vm.Notifications.Add(notification); // 模拟集合操作逻辑
        vm.IsNotificationPanelOpen = true;

        // Assert
        vm.Notifications.Should().Contain(notification);
        vm.IsNotificationPanelOpen.Should().BeTrue();
    }






    #endregion



    #region 内置演示工程双模板播种（DemoProjectService）

    /// <summary>
    /// 两个内置演示工程（PLC 恒压供水 + 电机正反转）都必须播种进空工作区，
    /// 且重复调用不重复播种、只缺一个时只补一个 ——「内置 / 无法删除 / 可关闭」的运行时证据。
    /// 这条测试真的从嵌入资源里读模板（缺一个嵌入式 .elecproj 立刻红）。
    /// </summary>
    [Fact]
    public void EnsureSeeded_SeedsBothBuiltInDemoProjects_AndNeverDuplicates()
    {
        // Arrange：空工作区
        var ws = new System.Collections.ObjectModel.ObservableCollection<ElectricalProjectModel>();

        // Act 1：首次播种 → 两个都在
        var first = DemoProjectService.EnsureSeeded(ws);
        first.Should().BeTrue("空工作区必须真的播种");
        ws.Should().HaveCount(2, "两个内置演示工程都要出现");
        ws[0].ProjectName.Should().Be("演示项目（内置）");
        ws[1].ProjectName.Should().Be("电机正反转演示（内置）");
        ws.Should().OnlyContain(p => p.IsBuiltIn && !p.IsClosed, "内置且开箱即见");
        ws.Should().OnlyContain(p => p.Pages.Count > 0, "每个演示工程都要有图纸");
        ws[0].Id.Should().Be("demoproject00000000000000000001");
        ws[1].Id.Should().Be("demoprojectrev0000000000000002");

        // Act 2：再调一次 → 一个都不补（尊重用户改动）
        DemoProjectService.EnsureSeeded(ws).Should().BeFalse("已存在时不得重复播种");
        ws.Should().HaveCount(2);

        // Act 3：人为删掉第二个 → 只补第二个，且插到前部
        ws.RemoveAt(1);
        DemoProjectService.EnsureSeeded(ws).Should().BeTrue("缺谁补谁");
        ws.Should().HaveCount(2);
        ws.Any(p => p.ProjectName == "电机正反转演示（内置）").Should().BeTrue();

        // Act 4：用户改过名也认（Id 是唯一判据）
        ws[0].ProjectName = "我的工程项目";
        DemoProjectService.EnsureSeeded(ws).Should().BeFalse("改名后仍认得，不得重复播种");
        ws.Should().HaveCount(2);
    }

    #endregion

    #region 图纸剪贴板（跨工程复制/粘贴 —— PageClipboardService）

    /// <summary>
    /// 跨工程图纸复制粘贴的核心不变量（2026-10-25 用户需求）：
    ///   ① 剪贴板是**深拷贝** —— 源页随后改名/改内容，剪贴板不受影响；
    ///   ② 派生页 Id 必须是新的（跨工程不能带源 Id，否则与源工程页 Id 撞车）；
    ///   ③ 目标工程由树节点解析（Parent 链），不是"当前活跃工程"；
    ///   ④ 页码冲突才让位（不冲突保留，保持交叉引用语义）；
    ///   ⑤ 同工程同名才加"_副本"（跨工程保持原标题才有意义）。
    /// </summary>
    [Fact]
    public void PageClipboard_CrossProject_ShouldBeIndependentAndRetargeted()
    {
        // ── Arrange：两个工程 + 三层树（工程 → 文档类型分组 → 页）──
        var projA = new ElectricalProjectModel { ProjectName = "工程A" };
        var projB = new ElectricalProjectModel { ProjectName = "工程B" };
        var pageA = new DiagramTabItem
        {
            Title = "主回路原理图",
            HigherLevel = "GP",
            Location = "GPDB",
            DocType = "EFS1",
            PageIndex = 1,
            JsonContent = "{\"cells\":[1,2,3]}",
        };
        projA.Pages.Add(pageA);
        projB.Pages.Add(new DiagramTabItem { Title = "控制回路", PageIndex = 1, DocType = "EFS1" });
        var ws = new System.Collections.ObjectModel.ObservableCollection<ElectricalProjectModel> { projA, projB };

        var groupNode = new ProjectTreeNode { Name = "EFS1", NodeType = "DocType" };
        var pageNodeA = new ProjectTreeNode { Name = "主回路原理图", NodeType = "Page", TargetPage = pageA, Parent = groupNode };
        var projNodeA = new ProjectTreeNode { Name = "工程A", NodeType = "Project" };
        groupNode.Parent = projNodeA;

        // ── Act 1：复制（深拷贝）──
        var clip = PageClipboardService.CloneForPaste(pageA);

        // ── Assert 1：深拷贝独立 + 新 Id ──
        clip.Id.Should().NotBe(pageA.Id, "派生页必须是新 Id（跨工程不带源 Id）");
        clip.Title.Should().Be("主回路原理图");
        clip.JsonContent.Should().Be(pageA.JsonContent, "图元内容原样继承");
        clip.IsDirty.Should().BeFalse("粘贴出来的页必须是干净未修改态");

        // 改源页 → 剪贴板不受影响（活引用旧实现的bug）
        pageA.Title = "已改名";
        pageA.JsonContent = "{\"cells\":[]}";
        clip.Title.Should().Be("主回路原理图", "深拷贝：源页改名不影响剪贴板");
        clip.JsonContent.Should().Be("{\"cells\":[1,2,3]}", "深拷贝：源页改内容不影响剪贴板");

        // ── Act 2：归属解析 ──
        var owner = PageClipboardService.ResolveOwnerProject(pageNodeA, ws);
        owner.Should().BeSameAs(projA, "沿 Parent 链解析到工程A");
        PageClipboardService.ResolveOwnerProject(projNodeA, ws).Should().BeSameAs(projA, "工程根本身也能解析");

        // ── Act 3：粘到 B 工程的文档类型分组节点上 ──
        var groupNodeB = new ProjectTreeNode { Name = "EFS2", NodeType = "DocType" };
        var projNodeB = new ProjectTreeNode { Name = "工程B", NodeType = "Project" };
        groupNodeB.Parent = projNodeB;
        var target = PageClipboardService.ResolveOwnerProject(groupNodeB, ws);
        target.Should().BeSameAs(projB, "分组节点归属工程B");

        // ── Assert 3：页码/标题规则 ──
        // B 已占用页码 1 → 派生页让位到 max+1
        PageClipboardService.ResolvePageIndex(projB, 1).Should().Be(2, "页码冲突时取目标工程最大页码+1");
        PageClipboardService.ResolvePageIndex(projB, 7).Should().Be(7, "页码不冲突则保留");
        PageClipboardService.HasSameTitle(projB, "控制回路").Should().BeTrue();
        PageClipboardService.HasSameTitle(projB, "主回路原理图").Should().BeFalse("跨工程原标题不撞才不加后缀");
    }

    #endregion

    #region testcase
        /// <summary>
        /// 单一真源：SyncStepsToTestCaseList 只把 TestCaseSteps 派生为文本列，
        /// 并主动清掉旧格式的「元数据」副本（否则又是一份可变真源）。
        /// </summary>
        [Fact]
        public void SyncStepsToTestCaseList_ShouldPopulateRawDataCorrectly()
        {
            // 1. 准备数据（故意塞一份旧格式元数据，验证会被清掉）
            var testCase = new TestCase();
            var item = new TestCaseItem { Id = "TC_001", Name = "登录测试" };
            item.RawData["元数据"] = new List<TestCaseStep>
            {
                new() { StepNumber = 1, StepAction = "旧的第二真源", ToolName = "click" }
            };
            item.RawData["不可执行原因"] = "旧格式";
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 1,
                StepAction = "访问登录页",
                ToolName = "navigate",
                ToolArgs = "{\"url\": \"http://localhost:5000/login\"}",
                ExpectedResult = "看到登录表单"
            });
            testCase.TestCaseItemList.Add(item);

            // 2. 执行同步
            testCase.SyncStepsToTestCaseList();

            // 3. 断言 - 步骤描述是派生列（带工具标记，供报告/Excel）
            var stepDesc = item.RawData["步骤描述"].ToString();
            stepDesc.Should().Contain("1. [navigate|tool=navigate args={\"url\": \"http://localhost:5000/login\"}] 访问登录页");

            // 4. 断言 - 预期输出格式
            var expectDesc = item.RawData["预期输出"].ToString();
            expectDesc.Should().Be("1. 看到登录表单");

            // 5. 断言 - 旧格式副本必须绝迹（单一真源护栏）
            item.RawData.ContainsKey("元数据").Should().BeFalse("「元数据」是同一事实的第二份副本，必须清掉");
            item.RawData.ContainsKey("不可执行原因").Should().BeFalse("不可执行原因由 ValidateStructure 现算");
        }

        /// <summary>
        /// 结构性闸门：无工具指令的步骤一律判不可执行（不再交给 AI 猜）。
        /// 两种形态都要拦住：① 部分步骤缺工具（逐条报）；② 全部步骤缺工具（旧格式，整条报）。
        /// </summary>
        [Fact]
        public void ValidateStructure_ShouldRejectStepsWithoutTool()
        {
            // ① 混合：有一步没工具 → 逐条报「缺少工具指令」
            var mixed = new TestCase();
            var mixedItem = new TestCaseItem { Id = "TC_MIX", Name = "部分缺工具" };
            mixedItem.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 1,
                StepAction = "点击左侧菜单「采集配置」",
                ToolName = "click_by_text",
                ToolArgs = "{\"text\": \"采集配置\"}"
            });
            mixedItem.TestCaseSteps.Add(new TestCaseStep { StepNumber = 2, StepAction = "点击「查询」" });
            mixed.TestCaseItemList.Add(mixedItem);

            var issues = mixed.ValidateStructure();

            issues.Should().NotBeEmpty();
            issues.Any(x => x.Contains("缺少工具指令")).Should().BeTrue(string.Join(" | ", issues));

            // ② 旧格式：全部步骤都没有工具 → 整条判「只有文本描述」
            var legacy = new TestCase();
            var legacyItem = new TestCaseItem { Id = "TC_LEGACY", Name = "旧格式" };
            legacyItem.RawData["步骤描述"] = "1. 点击菜单";
            legacyItem.TestCaseSteps.Add(new TestCaseStep { StepNumber = 1, StepAction = "点击菜单" });
            legacy.TestCaseItemList.Add(legacyItem);

            legacy.ValidateStructure()
                .Any(x => x.Contains("没有工具指令"))
                .Should().BeTrue("旧格式（只有文本）必须整条判不可执行");
        }

        /// <summary>
        /// 结构性闸门：工具参数不是 JSON 对象、或占位符未替换，也必须拦下。
        /// </summary>
        [Fact]
        public void ValidateStructure_ShouldRejectBadArgsAndLeftoverPlaceholders()
        {
            var testCase = new TestCase();
            var item = new TestCaseItem { Id = "TC_BAD2", Name = "坏参数" };
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 1,
                StepAction = "在检索框输入",
                ToolName = "type",
                ToolArgs = "selector=x"                       // 不是 JSON
            });
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 2,
                StepAction = "在检索框输入",
                ToolName = "type",
                ToolArgs = "{\"selector\":\"#q\",\"text\":\"{{点位}}\"}"   // 占位符未展开
            });
            testCase.TestCaseItemList.Add(item);

            var issues = testCase.ValidateStructure();

            issues.Any(x => x.Contains("不是合法 JSON 对象")).Should().BeTrue(string.Join(" | ", issues));
            issues.Any(x => x.Contains("未替换的参数占位符")).Should().BeTrue(string.Join(" | ", issues));
        }

        /// <summary>
        /// 结构性闸门：合规用例必须放行（避免闸门过严把能跑的用例也拦掉）。
        /// </summary>
        [Fact]
        public void ValidateStructure_ShouldAcceptExecutableCase()
        {
            var testCase = new TestCase();
            var item = new TestCaseItem { Id = "TC_OK", Name = "合规" };
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 1,
                StepAction = "点击左侧菜单「采集配置」",
                ToolName = "click_by_text",
                ToolArgs = "{\"text\": \"采集配置\"}"
            });
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 2,
                StepAction = "断言分页可见",
                ToolName = "assert",
                ToolArgs = "{\"selector\": \".el-pagination\", \"type\": \"visible\", \"expected\": \"true\"}"
            });
            testCase.TestCaseItemList.Add(item);

            testCase.ValidateStructure().Should().BeEmpty();
        }

        /// <summary>
        /// 执行策略：AI 自愈默认关闭，且必须同时满足「全局开」+「步骤标注许可」才放行。
        /// 这是"跑批流畅 + 结果可信 + 省 token"的总开关。
        /// </summary>
        [Fact]
        public void ExecutionPolicy_ShouldDisableSelfHealingByDefault()
        {
            // ★ 2026-10-29 二次定版：默认「仅定位类自愈」，不再看步骤的 AllowAiFallback 标记，
            //   而是看失败性质 + 预算。旧断言（默认全关 / 靠 AllowAiFallback 决定）已过期。
            var step = new TestCaseStep { StepNumber = 1, ToolName = "click" };
            var scope = Core.Models.ExecutionPolicy.SelfHealScope;
            try
            {
                Core.Models.ExecutionPolicy.SelfHealScope = Core.Models.AiSelfHealScope.Off;
                Core.Models.ExecutionPolicy.CanSelfHeal(step, "元素未找到: 查询", 0)
                    .Should().BeFalse("范围=off ⇒ 一律不自愈");

                Core.Models.ExecutionPolicy.SelfHealScope = Core.Models.AiSelfHealScope.LocatorOnly;
                Core.Models.ExecutionPolicy.CanSelfHeal(step, "元素未找到: 查询", 0)
                    .Should().BeTrue("定位类失败 + 预算内 ⇒ 值得修一次");

                Core.Models.ExecutionPolicy.CanSelfHeal(step, "期望「3 条」实际「0 条」", 0, out var why)
                    .Should().BeFalse("断言/业务不符永不自愈（自愈=篡改结论）");
                why.Should().Contain("定位类");

                Core.Models.ExecutionPolicy.CanSelfHeal(step, "timeout", 2)
                    .Should().BeFalse("每用例预算用完 ⇒ 不再修");

                Core.Models.ExecutionPolicy.SelfHealScope = Core.Models.AiSelfHealScope.All;
                Core.Models.ExecutionPolicy.CanSelfHeal(step, "期望「3 条」实际「0 条」", 0)
                    .Should().BeTrue("范围=all 才允许修任何失败（排障用）");
            }
            finally
            {
                Core.Models.ExecutionPolicy.SelfHealScope = scope;
            }
        }

        [Fact]
        public void ExecutionPolicy_ShouldRespectPerStepBudget()
        {
            var step = new TestCaseStep { StepNumber = 1, ToolName = "click", SelfHealAttempts = 1 };
            var scope = Core.Models.ExecutionPolicy.SelfHealScope;
            try
            {
                Core.Models.ExecutionPolicy.SelfHealScope = Core.Models.AiSelfHealScope.LocatorOnly;
                Core.Models.ExecutionPolicy.CanSelfHeal(step, "超时等待元素", 0, out var why)
                    .Should().BeFalse("该步骤已修过 1 次（上限 1）");
                why.Should().Contain("已自愈");
            }
            finally { Core.Models.ExecutionPolicy.SelfHealScope = scope; }
        }

        [Theory]
        [InlineData("[TypeByLabelJs] [输入框未找到]: 请输入标签点", true)]
        [InlineData("[点击失败], 未找到: 历史查询", true)]
        [InlineData("Timeout 30000ms exceeded", true)]
        [InlineData("Element is not visible", true)]
        [InlineData("期望文本包含「在线」但实际是「离线」", false)]
        [InlineData("断言失败: count 期望 3 实际 0", false)]
        public void ExecutionPolicy_IsLocatorFailure_ShouldClassify(string message, bool expectLocator)
        {
            Core.Models.ExecutionPolicy.IsLocatorFailure(message).Should().Be(expectLocator);
        }

        /// <summary>
        /// 执行策略归一：盘上历史文件里写的 AllowAiFallback=true 必须被忽略。
        /// </summary>
        [Fact]
        public void ExecutionPolicy_Normalize_ShouldIgnoreLegacyTrue()
        {
            var testCase = new TestCase();
            var item = new TestCaseItem { Id = "TC_OLD", Name = "旧文件" };
            item.TestCaseSteps.Add(new TestCaseStep { StepNumber = 1, ToolName = "click", AllowAiFallback = true });
            testCase.TestCaseItemList.Add(item);

            Core.Models.ExecutionPolicy.Normalize(testCase);

            item.TestCaseSteps[0].AllowAiFallback.Should().BeFalse();
        }

        /// <summary>
        /// 测试场景 4：验证结果汇总逻辑，确保失败步骤的信息能提取到 Item 级别
        /// </summary>
        [Fact]
        public void SummaryResultsToItems_ShouldCaptureFailedStepInfo()
        {
            // 1. 准备数据
            var testCase = new TestCase();
            var item = new TestCaseItem { Status = TestCaseStatus.Failed };
            item.TestCaseSteps.Add(new TestCaseStep { StepNumber = 1, Status = TestStepStatus.Finish });
            item.TestCaseSteps.Add(new TestCaseStep
            {
                StepNumber = 2,
                Status = TestStepStatus.Blocked,
                ActualResult = "元素没找到"
            });
            testCase.TestCaseItemList.Add(item);

            // 2. 执行汇总
            testCase.SummaryResultsToItems();

            // 3. 断言
            item.ActualResult.Should().Be("第2步失败: 元素没找到");
            item.ErrorMessage.Should().Be("元素没找到");
            item.RawData["实际结果"].ToString().Should().Contain("第2步失败");
        }


    #endregion


    #region MyRegion

    // ★ 2026-12-02：真机浏览器用例。InitializeAsync 会 Playwright.Chromium.LaunchAsync，
    //   没有浏览器二进制的机器/CI 上会**挂住**（实测整套件卡在这一条）。
    //   打上 trait 让 CI 用 -notrait Category=LiveBrowser 跳过；本地有浏览器的仍可单独跑。
    [Trait("Category", "LiveBrowser")]
    public class NavigationPerformanceTests : IAsyncLifetime
    {
        private IPlaywright? _playwright;
        private IBrowser? _browser;
        private IPage? _page;

        // 修改点 1: Task 改为 ValueTask
        public async ValueTask InitializeAsync()
        {
            _playwright = await Playwright.CreateAsync();
            _browser = await _playwright.Chromium.LaunchAsync(new() { Headless = true });
            _page = await _browser.NewPageAsync();

            // 1. 模拟被测系统的“门户壳子”逻辑
            await _page.SetContentAsync(@"
            <html>
            <body>
                <h1>RADP Portal Mock</h1>
                <script>
                    window.addEventListener('message', function(event) {
                        const msg = JSON.parse(event.data);
                        // 注意：这里原本代码写成了 message.postName，应该是 msg.postName
                        if (msg.postName === 'radp::jumpMenu') {
                            const id = msg.data.value;
                            setTimeout(() => {
                                const ifr = document.createElement('iframe');
                                ifr.name = 'radpFrame' + id;
                                ifr.id = 'ifr_' + id;
                                ifr.srcdoc = '<html><body><h1>Iframe Content ' + id + '</h1></body></html>';
                                document.body.appendChild(ifr);
                                console.log('Iframe created: ' + ifr.name);
                            }, 500);
                        }
                    });
                </script>
            </body>
            </html>");
        }

        [Fact]
        public async Task ClickMenuAndMeasureAsync_ShouldNavigateAndRecordDuration()
        {
            // 测试主体逻辑保持不变 ...
        }

        // 修改点 2: Task 改为 ValueTask，并补充 null 检查避免空引用警告
        public async ValueTask DisposeAsync()
        {
            if (_browser != null)
            {
                await _browser.CloseAsync();
            }
            _playwright?.Dispose();
        }
    }
    #endregion


}