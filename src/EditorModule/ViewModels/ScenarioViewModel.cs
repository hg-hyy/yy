using Core.Enums;
using Core.Helpers;
using Core.Events;
using Core.Interfaces;
using Core.Models;
using Markdig;
using Shared.Extensions;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Tools.Services;

namespace EditorModule.ViewModels;


public class ScenarioViewModel : BindableBase
{
    // 1. 所有的标签页
    public ObservableCollection<ScenarioTabModel> Tabs { get; } = new();

    private bool _isDirty;
    public bool IsDirty
    {
        get => _isDirty;
        set => SetProperty(ref _isDirty, value);
    }

    private string _rawGherkin;
    public string RawGherkin
    {
        get => _rawGherkin;
        set
        {
            if (SetProperty(ref _rawGherkin, value))
            {
                ParseGherkinToSteps();
            }
        }
    }

    private bool _isExecuting;
    public bool IsExecuting
    {
        get => _isExecuting;
        set => SetProperty(ref _isExecuting, value);
    }

    private string _syncingTabId = null; // 记录正在同步的 tab id

    private ScenarioTabModel _activeTab;
    public ScenarioTabModel ActiveTab
    {
        get => _activeTab;
        set
        {
            // 先移除旧 Tab 的监听
            if (_activeTab != null)
                _activeTab.PropertyChanged -= OnTabPropertyChanged;

            if (SetProperty(ref _activeTab, value))
            {
                _syncingTabId = value?.Id;

                try
                {
                    if (value != null)
                    {
                        _ea.GetEvent<ActiveTabChangedEvent>().Publish(value);
                        _documentService.SetActiveDocument(value.FilePath, value.Content, value.Language, value.Title);
                        // 挂载新监听
                        value.PropertyChanged += OnTabPropertyChanged;

                        value.IsActive = true;

                        RawGherkin = value.Content;

                        SyncWebviewWithTab(value);
                    }
                    else
                    {
                        _documentService.ClearActiveDocument();
                        RawGherkin = string.Empty;

                        // 最后一个 Tab 关闭时一并收起预览层,否则右侧会残留上一个文档的预览
                        _ea.GetEvent<ToggleMonacoPreviewEvent>().Publish(new MonacoPreviewPayload { IsVisible = false });
                        _ea.GetEvent<MonacoTransferTextEvent>().Publish("__HIDE_EDITOR__");
                    }
                }
                finally
                {
                    // BeginInvoke 改为:
                    Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _syncingTabId = null;
                    }), System.Windows.Threading.DispatcherPriority.Input); // Input 比 Background 晚
                }


                // ✅ 关键:手动触发一次命令状态刷新
                RunCommand.RaiseCanExecuteChanged();

                // 切换 Tab 时取消正在进行的 AI 补全 / 退出 AI Diff 审阅态
                CancelAiCompletion();
                _ea.GetEvent<ClearAiEditDiffEvent>().Publish();
                ResetAiReviewState();
            }
        }
    }

    // 记录打开时的原始文本,用于对比是否修改
    private AiEditProposal _pendingProposal;

    // 记录提案所属的 Tab,避免切 Tab 后旧的 Diff 回执把状态套到新 Tab 上
    private string _proposalTabId;

    /// <summary>当前内容对应的编辑器视图是否已进入可视树(用于避免两个编辑器同时响应 AI 请求).</summary>
    private bool _isViewAttached;
    public bool IsViewAttached
    {
        get => _isViewAttached;
        set => SetProperty(ref _isViewAttached, value);
    }

    private bool _isReviewingAiEdit;
    public bool IsReviewingAiEdit
    {
        get => _isReviewingAiEdit;
        set => SetProperty(ref _isReviewingAiEdit, value);
    }

    private string _aiEditSummary;
    public string AiEditSummary
    {
        get => _aiEditSummary;
        set => SetProperty(ref _aiEditSummary, value);
    }

    private string _aiEditStats;
    public string AiEditStats
    {
        get => _aiEditStats;
        set => SetProperty(ref _aiEditStats, value);
    }

    // --- 命令 ---
    public DelegateCommand AcceptAiEditCommand { get; private set; }
    public DelegateCommand RejectAiEditCommand { get; private set; }
    public DelegateCommand RunCommand { get; }
    public DelegateCommand SaveCommand { get; }
    public DelegateCommand ClearCommand { get; }
    public DelegateCommand<string> CloseBatchCommand { get; }
    public DelegateCommand<string> NavigateTabCommand { get; }
    public DelegateCommand<ScenarioTabModel> CloseTabCommand { get; }
    public DelegateCommand NewTempFileCommand { get; }
    public DelegateCommand OpenLogPanelCommand { get; }

    #region ctor

    private IRegionManager _regionManager;

    private readonly IEventAggregator _ea;

    private readonly ScenarioService _scenarioService;

    private readonly IStorageService _storageService;

    private IDocumentService _documentService;

    // ★ 用于消费"对话创建文件 → 编辑器打开"的待处理请求
    private readonly IStudioInterface _appContext;
    private int _drainRetry;

    public ScenarioViewModel(
        IEventAggregator ea, 
        IRegionManager regionManager,
        ScenarioService scenarioService, 
        IStorageService storageService, 
        IDocumentService documentService,
        IStudioInterface appContext)
    {
        _ea = ea;

        _scenarioService = scenarioService;

        _storageService = storageService;

        _regionManager = regionManager;

        _documentService = documentService;

        _appContext = appContext;

        // 运行按钮的执行条件:必须选中文件 且 该文件处于预览模式
        RunCommand = new DelegateCommand(
                async () => await ExecuteScenarioAsync(),
                () => CanExecuteRun()
            ).ObservesProperty(() => ActiveTab)      // 观察 Tab 切换
             .ObservesProperty(() => IsExecuting);   // 观察执行状态(防止重复点击)


        CloseTabCommand = new DelegateCommand<ScenarioTabModel>(OnCloseTab);

        CloseBatchCommand = new DelegateCommand<string>(OnCloseBatch);

        NavigateTabCommand = new DelegateCommand<string>(OnNavigateTab);

        OpenLogPanelCommand = new DelegateCommand(OnToggleLogPanel);

        NewTempFileCommand = new DelegateCommand(() =>
        {
            var newTab = new ScenarioTabModel
            {
                Title = $"Untitled-{Tabs.Count + 1}.feature",
                Content = "Feature: \n  Scenario: ",
                IsDirty = true,
                IsPreviewMode = false,
                FilePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.feature")
            };
            Tabs.Add(newTab);
            ActiveTab = newTab;
        });

        SaveCommand = new DelegateCommand(OnSave, () => !IsExecuting)
                                .ObservesProperty(() => IsExecuting);
        ClearCommand = new DelegateCommand(OnClear);

        // 订阅打开文件的事件
        _ea.GetEvent<SelectScenarioEvent>().Subscribe(OnScenarioSelected);

        _ea.GetEvent<SelectTestScriptEvent>().Subscribe(OnTestScriptSelected);

        _ea.GetEvent<SelectSkillModelEvent>().Subscribe(OnSkillModelSelected);

        // 订阅 Webview2 回传内容
        _ea.GetEvent<MonacoTextChangedEvent>().Subscribe(OnMonacoTextChanged);

        // 在ViewModel构造函数里,确保这行存在
        _ea.GetEvent<MonacoFontsizeChangedEvent>().Subscribe(OnMonacoFontSizeChanged, ThreadOption.UIThread);
        //                                                                             ↑ 加上UIThread,省去Dispatcher.Invoke

        _ea.GetEvent<OpenRawFileEvent>().Subscribe(OnOpenRawFile);

        // ★ Monaco 就绪(JS READY)后回推当前 Tab 内容.
        //   解决时序竞态:MonacoView 可能晚于内容推送才被创建(首次打开文件时),
        //   一次性 MonacoTransferTextEvent 会丢 → 编辑器空白.此处以"就绪即回推"
        //   保证内容最终一定到达(幂等,重复推送无副作用).
        _ea.GetEvent<MonacoReadyEvent>().Subscribe(() =>
        {
            SyncWebviewWithTab(ActiveTab);
            // Monaco 就绪时把视图侧真实字号回推,避免 READY 时硬编码 14 覆盖用户选择
            _ea.GetEvent<WebViewSizeEvent>().Publish(FontSize);
        });

        _ea.GetEvent<NavigateTabEvent>().Subscribe(OnNavigateTab);

        _ea.GetEvent<RunFileCommandEvent>().Subscribe(OnRunFile);


        AcceptAiEditCommand = new DelegateCommand(() =>
        {
            _ea.GetEvent<AiEditCommandEvent>().Publish("accept");
            // 不要动 MonacoTransferTextEvent!
        });

        RejectAiEditCommand = new DelegateCommand(() =>
        {
            _ea.GetEvent<AiEditCommandEvent>().Publish("reject");
            IsReviewingAiEdit = false;
        });



        _ea.GetEvent<AiEditRequestEvent>().Subscribe(req =>
        {
            // AvalonView 与 ScenarioView 的 VM 同时存活:只让当前显示在 ContentRegion 的编辑器响应
            if (!IsViewAttached) return;

            if (ActiveTab == null)
            {
                LogService.Instance.AddLog("AiEdit", "请先打开一个文档", "warning");
                return;
            }

            // ✅ 填充文档上下文,然后重新 Publish 给 ChatPanelViewModel 处理
            req.CurrentContent = ActiveTab.Content;
            req.Language = ActiveTab.Language.ToLower();
            req.FilePath = ActiveTab.FilePath;

            // 用带内容的 request 再 publish 一次(ChatPanelViewModel 二次接收)
            _ea.GetEvent<AiEditRequestWithContentEvent>().Publish(req);
        });

        // 监听 AI 返回提案,推送给 Monaco
        _ea.GetEvent<AiEditProposalEvent>().Subscribe(proposal =>
        {
            if (!IsViewAttached || proposal == null || ActiveTab == null) return;

            // 提案是异步生成的:期间用户可能切了 Tab 或继续编辑.
            // 原文与当前内容不一致时直接丢弃,避免把 A 文档的 Diff 套到 B 文档上.
            if (proposal.OriginalContent != null && proposal.OriginalContent != ActiveTab.Content)
            {
                LogService.Instance.AddLog("AiEdit",
                    "AI 修改提案与当前文档内容不一致（已切换 Tab 或继续编辑），已忽略。", "warning");
                return;
            }

            _pendingProposal = proposal;
            _proposalTabId = ActiveTab.Id;
            _ea.GetEvent<SendAiEditToMonacoEvent>().Publish(proposal);
        });

        // 监听 Monaco diff ready(Monaco 渲染完成后回调)
        _ea.GetEvent<AiEditProposalReadyEvent>().Subscribe(ready =>
        {
            // 提案产生后用户可能已切走 Tab,此时不要在新 Tab 上显示审阅条
            if (!IsViewAttached || _pendingProposal == null || ActiveTab?.Id != _proposalTabId) return;

            IsReviewingAiEdit = true;
            AiEditSummary = _pendingProposal?.Summary ?? "AI 已完成修改";
            AiEditStats = $"+{ready.AddedLines} 行  -{ready.RemovedLines} 行";
            LogService.Instance.AddLog("Debug", "收到 JS 的 Diff 准备就绪通知", "info");
        }, ThreadOption.UIThread);

        // 监听最终决定
        _ea.GetEvent<AiEditDecisionEvent>().Subscribe(decision =>
        {
            // 编辑器已切走时忽略迟到的回执
            if (!IsViewAttached || ActiveTab?.Id != _proposalTabId)
            {
                ResetAiReviewState();
                return;
            }

            if (decision.Accepted && !string.IsNullOrEmpty(decision.FinalContent))
            {
                ApplyEditorContent(decision.FinalContent);
                LogService.Instance.AddLog("AiEdit", "已接受 AI 修改，记得保存", "success");
            }
            else
            {
                LogService.Instance.AddLog("AiEdit", "已拒绝 AI 修改", "info");
            }
            ResetAiReviewState();
        }, ThreadOption.UIThread);
    }

    #endregion

    #region 字体

    public ObservableCollection<int> FontSizes { get; } = new()
{ 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30 };

    private bool _isUpdatingFromJs = false;

    private int _fontSize = 14;
    public int FontSize
    {
        get => _fontSize;
        set
        {
            // 边界保护
            value = Math.Min(Math.Max(value, 14), 30);

            if (SetProperty(ref _fontSize, value))
            {
                // 只有 UI 操作才发给 JS
                if (!_isUpdatingFromJs)
                {
                    // 发给 JS 用 setFontSize() 而不是 updateOptions 直接调
                    _ea.GetEvent<WebViewSizeEvent>().Publish(value);
                }
            }
        }
    }

    private void OnMonacoFontSizeChanged(int size)
    {
        if (size < 14 || size > 30) return;
        if (size == _fontSize) return;

        _isUpdatingFromJs = true;
        try
        {
            FontSize = size;
        }
        finally
        {
            _isUpdatingFromJs = false;
        }
    }

    #endregion


    private const double DefaultWidth = 300;

    private double _lastAiWidth = DefaultWidth;

    private bool _isLogOpen = false;
    public bool IsLogOpen
    {
        get => _isLogOpen;
        set => SetProperty(ref _isLogOpen, value);
    }

    private GridLength _logPanelWith = new GridLength(0);
    public GridLength LogPanelWith
    {
        get => _logPanelWith;
        set
        {
            SetProperty(ref _logPanelWith, value);
            if (value.Value > 0) _lastAiWidth = value.Value;
        }
    }

    public void OnToggleLogPanel()
    {
        LogPanelWith = IsLogOpen ? new GridLength(0) : new GridLength(_lastAiWidth);
        IsLogOpen = !IsLogOpen;
    }

    public void OnOpenLogPanel()
    {
        LogPanelWith = IsLogOpen ? new GridLength(_lastAiWidth) : new GridLength(DefaultWidth);
        IsLogOpen = !IsLogOpen;
    }


    #region monaco

    private bool CanExecuteRun()
    {
        if (ActiveTab == null || IsExecuting) return false;

        // 业务场景:进入预览(步骤视图)后才能运行
        if (IsFeatureTab(ActiveTab)) return ActiveTab.IsPreviewMode;

        // 脚本类文件:直接走终端执行,不要求预览模式
        return !string.IsNullOrEmpty(ActiveTab.FilePath)
            && File.Exists(ActiveTab.FilePath)
            && RunnableScriptExtensions.Contains(Path.GetExtension(ActiveTab.FilePath));
    }

    /// 当用户在资源管理器点击某个场景时触发
    private void OnScenarioSelected(ScenarioModel model)
    {
        if (model == null) return;

        var p = new NavigationParameters();

        p.Add("Mode", "Scenario"); // 标记现在是自动化模式

        _regionManager.RequestNavigate("MonacoRegion", "MonacoView", p);

        // 查重:JSON 场景的 Id 稳定;原始 .feature 每次扫描资源树都会生成新 Id,
        // 只按 Id 会在"保存→刷新资源树→再双击"时开出重复 Tab,因此再按物理路径匹配.
        var tab = Tabs.FirstOrDefault(t => t.Id == model.Id)
                  ?? Tabs.FirstOrDefault(t =>
                        !string.IsNullOrEmpty(model.FilePath)
                        && !string.IsNullOrEmpty(t.FilePath)
                        && string.Equals(t.FilePath, model.FilePath, StringComparison.OrdinalIgnoreCase));

        bool refreshed = false;

        if (tab == null)
        {
            // 原始文件以磁盘为准(资源树中的 Content 只是扫描时的快照)
            string content = model.Content ?? string.Empty;
            if (!string.IsNullOrEmpty(model.FilePath) && File.Exists(model.FilePath)
                && Path.GetExtension(model.FilePath).ToLowerInvariant() is ".feature" or ".txt")
            {
                try { content = File.ReadAllText(model.FilePath, Encoding.UTF8); }
                catch (Exception ex)
                {
                    LogService.Instance.AddLog("Editor", $"读取场景文件失败: {ex.Message}", "warning");
                }
            }

            tab = new ScenarioTabModel
            {
                Id = model.Id,
                Title = model.Name + ".feature",
                Content = content,
                OriginalContent = content,
                FilePath = model.FilePath,
                UnderlyingModel = model,
                StepNumber = 12, // Scenario 对应的步数
                IsPreviewMode = false,
                Icon = "\uEc20", // Gherkin 图标
                IconColor = "#4EC9B0",
                IsActive = true,
                IsDirty = false,

            };

            Tabs.Add(tab);
        }
        else if (!tab.IsDirty)
        {
            refreshed = TryRefreshScenarioTabFromDisk(tab);
        }

        if (!ReferenceEquals(ActiveTab, tab))
            ActiveTab = tab;
        else if (refreshed)
            SyncWebviewWithTab(tab);
    }

    /// <summary>未修改的 Tab 重新打开时跟随磁盘内容;返回内容是否发生变化.</summary>
    private static bool TryRefreshScenarioTabFromDisk(ScenarioTabModel tab)
    {
        if (string.IsNullOrEmpty(tab.FilePath) || !File.Exists(tab.FilePath)) return false;

        // JSON 场景文件里存的是模型对象(Gherkin 在 Content 字段中),不能直接当正文读入
        if (Path.GetExtension(tab.FilePath).ToLowerInvariant() is not (".feature" or ".txt")) return false;

        try
        {
            string disk = File.ReadAllText(tab.FilePath, Encoding.UTF8);
            if (disk == tab.Content) return false;

            tab.Content = disk;
            tab.OriginalContent = disk;
            tab.IsDirty = false;
            return true;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Editor", $"读取场景文件失败: {ex.Message}", "warning");
            return false;
        }
    }

    private void OnTestScriptSelected(TestScript testScript)
    {
        if (testScript == null) return;

        var p = new NavigationParameters();

        p.Add("Mode", "Scenario"); // 标记现在是业务场景模式

        _regionManager.RequestNavigate("MonacoRegion", "MonacoView", p);

        // 查重:根据 FilePath 或 Id 找到是否已打开
        var tab = Tabs.FirstOrDefault(t => t.Id == testScript.Id);

        if (tab == null)
        {
            tab = new ScenarioTabModel
            {
                Id = testScript.Id,
                Title = testScript.Name,
                Content = testScript.Content,
                OriginalContent = testScript.Content,
                FilePath = testScript.FilePath,
                UnderlyingModel = testScript,
                StepNumber = 12, // Scenario 对应的步数
                IsPreviewMode = false,
                Icon = "\uEc20", // Gherkin 图标
                IconColor = "#4EC9B0",
                IsActive = true,
                IsDirty = false,

            };

            Tabs.Add(tab);

            ActiveTab = tab;
        }
        if (ActiveTab.Id != testScript.Id)
        {
            ActiveTab = tab;
        }
    }

    private void OnSkillModelSelected(SkillModel skillModel)
    {
        if (skillModel == null) return;

        var p = new NavigationParameters();

        p.Add("Mode", "Scenario"); // 标记现在是业务场景模式

        _regionManager.RequestNavigate("MonacoRegion", "MonacoView", p);

        // 查重:根据 FilePath 或 Id 找到是否已打开
        var tab = Tabs.FirstOrDefault(t => t.Id == skillModel.Id);

        if (tab == null)
        {
            tab = new ScenarioTabModel
            {
                Id = skillModel.Id,
                Title = skillModel.Name,
                Content = skillModel.Content,
                OriginalContent = skillModel.Content,
                FilePath = skillModel.FilePath,
                UnderlyingModel = skillModel,
                StepNumber = 12, // Scenario 对应的步数
                IsPreviewMode = false,
                Icon = "\uEc20", // Gherkin 图标
                IconColor = "#4EC9B0",
                IsActive = true,
                IsDirty = false,

            };

            Tabs.Add(tab);

            ActiveTab = tab;
        }
        if (ActiveTab.Id != skillModel.Id)
        {
            ActiveTab = tab;
        }
    }

    private void OnMonacoTextChanged(string text)
    {
        // 如果正在同步 Tab 过程中,或者接收到了编辑器初始化时的空字符串,则忽略
        if (_syncingTabId != null || ActiveTab == null) return;
        if (text == ActiveTab.Content) return; // 内容没变就跳过
        // 只有当内容真的有意义,或者主动编辑时才同步
        ActiveTab.Content = text;
        _documentService.UpdateActiveContent(text);
        ActiveTab.IsDirty = (text != ActiveTab.OriginalContent);

        // 业务场景:编辑后实时重算步骤(执行中不打断状态展示)
        if (IsFeatureTab(ActiveTab) && !IsExecuting)
            RawGherkin = text;
    }

    /// <summary>
    /// 消费"对话/工具创建文件"留下的待打开请求(幂等,可重入).
    ///
    /// 由 ScenarioView 的 DataContextChanged / Loaded 调用:此刻 ScenarioView 已进入
    /// 可视树,MonacoRegion 才注册完成,才能安全地导航到 MonacoView 并推送内容.
    /// 若 MonacoRegion 仍未就绪,按有界次数重试(避免"视图刚创建就丢弃请求").
    /// </summary>
    public void TryDrainPendingEditorFile()
    {
        var store = _appContext.PendingEditorOpen;

        bool regionReady = _regionManager.Regions.Any(r => r.Name == "MonacoRegion");
        var pending = store.TryConsume(() => regionReady);

        if (pending != null)
        {
            _drainRetry = 0;
            OnOpenRawFile(pending);
            return;
        }

        // 区域尚未注册:保留请求,重试若干次(Background 优先级 → 等嵌套区域注册完)
        if (store.HasPending && _drainRetry < 20)
        {
            _drainRetry++;
            Application.Current.Dispatcher.BeginInvoke(
                new Action(TryDrainPendingEditorFile), DispatcherPriority.Background);
        }
        else
        {
            _drainRetry = 0;
        }
    }

    private void OnOpenRawFile(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;

        // 快路径(事件已到达)已消费该请求 → 销账,避免视图 Loaded 时重复打开
        _appContext.PendingEditorOpen.Complete(filePath);

        var p = new NavigationParameters();
        p.Add("Mode", "Scenario");
        _regionManager.RequestNavigate("MonacoRegion", "MonacoView", p);

        var existingTab = Tabs.FirstOrDefault(t =>
            !string.IsNullOrEmpty(t.FilePath)
            && string.Equals(t.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

        try
        {
            // 无论是否已经打开,都重新读取一遍最新内容
            // ★★★ 2026-11-17:Word/PDF 导出的文本带 CR 换行与 BEL 分隔符,
            //   Monaco 会把整段挤成一行,且内部出现方块乱码.
            //   只在缓冲区里规范化(用户不保存就不落盘),
            //   OriginalContent 同步规范化结果 ⇒ 一打开就不是"脏"状态.
            string content = Core.Helpers.TextNormalizer.Normalize(File.ReadAllText(filePath, Encoding.UTF8));

            if (existingTab != null)
            {
                // 有未保存修改时只激活,绝不用磁盘内容覆盖用户缓冲区
                bool refreshed = false;
                if (!existingTab.IsDirty)
                {
                    refreshed = !string.Equals(existingTab.Content, content, StringComparison.Ordinal);
                    existingTab.Content = content;
                    existingTab.OriginalContent = content; // 重置初始内容,消除 Dirty 标记
                    existingTab.IsDirty = false;
                }
                else if (!string.Equals(existingTab.Content, content, StringComparison.Ordinal))
                {
                    // 磁盘内容变了(如对话中 AI 刚重写该文件):缓冲区里是用户的未保存修改,
                    // 不能覆盖,但也不能静默 —— 否则用户以为"AI 改了却没生效".
                    LogService.Instance.AddLog("Editor",
                        $"「{existingTab.Title}」有未保存修改，已保留编辑器中的内容，磁盘上的新版本未加载。"
                        + "如需查看磁盘版本，请先保存或放弃当前修改后重新打开。", "warning");
                }

                _syncingTabId = existingTab.Id; // 提前上锁
                bool wasActive = ReferenceEquals(ActiveTab, existingTab);
                ActiveTab = existingTab; // 触发 Setter 进行编辑器渲染
                if (wasActive && refreshed) SyncWebviewWithTab(existingTab);

                // BeginInvoke 里释放
                Application.Current.Dispatcher.BeginInvoke(() => _syncingTabId = null,
                    DispatcherPriority.Input);
                return;
            }

            // 如果是新打开
            var tab = new ScenarioTabModel
            {
                Id = filePath,
                Title = Path.GetFileName(filePath),
                Content = content,
                OriginalContent = content,
                FilePath = filePath,
                UnderlyingModel = null,
                IsPreviewMode = false,
                Icon = "\uEAEB",
                IconColor = "#CCCCCC",
                IsDirty = false
            };

            Tabs.Add(tab);
            ActiveTab = tab;
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Editor", $"打开文件失败: {ex.Message}", "error");
        }
    }

    private void OnTabPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScenarioTabModel.IsPreviewMode))
        {
            SyncWebviewWithTab(ActiveTab);

            // ✅ 关键:当模式切换时,立即通知“运行”按钮刷新状态
            Application.Current.Dispatcher.Invoke(() =>
            {
                RunCommand.RaiseCanExecuteChanged();
            });
        }
    }

    private void SyncWebviewWithTab(ScenarioTabModel tab)
    {
        if (tab == null) return;

        if (IsFeatureTab(tab) && !IsExecuting)
            RawGherkin = tab.Content;   // 与编辑器内容保持一致,并刷新步骤

        if (tab.IsPreviewMode)
        {
            // 根据语言后缀决定预览方式
            if (IsFeatureTab(tab) || tab.Language is "TXT" or "JSON")
            {
                GenerateGherkinPreviewHtml(tab.Content);
            }
            else if (IsMarkdownTab(tab))
            {
                GenerateMarkdownPreviewHtml(tab.Content);
            }
            else
            {
                // 其他格式暂不支持预览,可根据需求处理
                LogService.Instance.AddLog("Editor", $"文件类型 {tab.Language} 暂不支持预览", "warning");
            }
        }
        else
        {
            string lang = IsFeatureTab(tab)
                ? "gherkin"
                : Path.GetExtension(tab.FilePath ?? "").ToLower() switch
            {
                ".feature" => "gherkin",
                ".json" => "json",
                ".py" => "python",
                ".md" => "markdown",
                ".js" => "javascript",
                ".html" => "html",
                _ => "plaintext"
            };


            _ea.GetEvent<ToggleMonacoLangueEvent>().Publish(lang);

            // 切换回编辑模式:隐藏预览并传值
            _ea.GetEvent<ToggleMonacoPreviewEvent>().Publish(new MonacoPreviewPayload { IsVisible = false });

            _ea.GetEvent<MonacoTransferTextEvent>().Publish(tab.Content);
        }
    }

    // 业务场景包括原始 .feature/.gherkin 文件,以及以 .json 持久化但内容为 Gherkin 的 ScenarioModel
    private static bool IsFeatureTab(ScenarioTabModel tab)
        => tab != null && (tab.Language is "FEATURE" or "GHERKIN" || tab.UnderlyingModel is ScenarioModel);

    private static bool IsMarkdownTab(ScenarioTabModel tab)
        => tab != null && tab.Language is "MD" or "MARKDOWN";

    private static readonly HashSet<string> RunnableScriptExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".py", ".js", ".ps1", ".bat", ".cmd", ".sh" };

    private void ResetAiReviewState()
    {
        _pendingProposal = null;
        _proposalTabId = null;
        IsReviewingAiEdit = false;
        AiEditSummary = null;
        AiEditStats = null;
    }

    /// <summary>切换 Tab 时取消 Monaco 内的幽灵补全(空结果 + Done 会让 JS 直接清空).</summary>
    private void CancelAiCompletion()
        => _ea.GetEvent<AiCompleteResultEvent>().Publish(new AiCompleteResult
        {
            Suggestion = "",
            IsStream = false,
            IsDone = true
        });

    /// <summary>AI 编辑落地:同步内容,脏标记,文档上下文,并刷新步骤/预览.</summary>
    private void ApplyEditorContent(string content)
    {
        if (ActiveTab == null) return;

        ActiveTab.Content = content;
        ActiveTab.IsDirty = content != ActiveTab.OriginalContent;
        _documentService.UpdateActiveContent(content);

        if (IsFeatureTab(ActiveTab))
        {
            RawGherkin = content;
            if (ActiveTab.IsPreviewMode) GenerateGherkinPreviewHtml(content);
        }
        else if (IsMarkdownTab(ActiveTab) && ActiveTab.IsPreviewMode)
        {
            GenerateMarkdownPreviewHtml(content);
        }
    }

    public async void OnRunFile()
    {
        try
        {
            if (ActiveTab == null) return;
            await RunScriptAsync(ActiveTab);
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Editor", $"运行失败: {ex.Message}", "error");
        }
    }

    /// <summary>脚本类文件:先落盘,再在终端里按扩展名选择解释器执行.</summary>
    private async Task RunScriptAsync(ScenarioTabModel tab)
    {
        if (tab == null) return;

        string ext = Path.GetExtension(tab.FilePath ?? "").ToLowerInvariant();
        if (!RunnableScriptExtensions.Contains(ext))
        {
            LogService.Instance.AddLog("Editor", $"文件类型 {ext} 不支持直接运行", "warning");
            return;
        }

        if (!SaveFileInternal(tab)) return;
        tab.IsDirty = false;
        tab.OriginalContent = tab.Content;

        string folder = Path.GetDirectoryName(tab.FilePath);
        string fileName = Path.GetFileName(tab.FilePath);
        string command = ext switch
        {
            ".py" => $"python \"{fileName}\"",
            ".js" => $"node \"{fileName}\"",
            ".ps1" => $"powershell -ExecutionPolicy Bypass -File \"{fileName}\"",
            ".bat" or ".cmd" => $"cmd /c \"{fileName}\"",
            ".sh" => $"bash \"{fileName}\"",
            _ => null
        };
        if (command == null) return;

        // 切到终端页,等终端完成视图切换后再投递命令(不阻塞调用方)
        _ea.GetEvent<SwitchLogTabEvent>().Publish(2);
        await Task.Delay(300);
        _ea.GetEvent<RunTerminalCommandEvent>().Publish($"cd \"{folder}\"; {command}\r");
        LogService.Instance.AddLog("Editor", $"已在终端运行：{fileName}", "info");
    }

    private void OnCloseTab(ScenarioTabModel tab)
    {
        if (tab == null) return;

        // 1. 保存逻辑 (保持你原有的逻辑)
        if (tab.IsDirty)
        {
            var result = MessageBox.Show($"文件「{tab.Title}」有未保存的更改，是否在关闭前保存？", "提示", MessageBoxButton.YesNoCancel);
            if (result == MessageBoxResult.Cancel) return;
            if (result == MessageBoxResult.Yes)
            {
                if (!SaveFileInternal(tab)) return;
            }
        }

        // 2. 执行移除
        int index = Tabs.IndexOf(tab);
        bool wasActive = (tab == ActiveTab);
        Tabs.Remove(tab);

        // 3. 焦点切换逻辑
        if (wasActive)
        {
            if (Tabs.Count > 0)
            {
                // 还有剩余 Tab,切到临近的一个
                ActiveTab = Tabs[Math.Max(0, index - 1)];
            }
            else
            {
                // 【关键】:最后一个关掉了,显式设为 null 触发上面的清理逻辑
                ActiveTab = null;
            }
        }
    }

    private void OnCloseBatch(string type)
    {
        if (ActiveTab == null && type != "All") return;

        var currentTabs = Tabs.ToList();
        var currentIndex = Tabs.IndexOf(ActiveTab);

        IEnumerable<ScenarioTabModel> targets = type switch
        {
            "All" => currentTabs,
            "Others" => currentTabs.Where(t => t != ActiveTab),
            "Right" => currentTabs.Skip(currentIndex + 1),
            "Left" => currentTabs.Take(currentIndex),
            _ => Enumerable.Empty<ScenarioTabModel>()
        };

        foreach (var tab in targets.ToList())
        {
            OnCloseTab(tab); // 内部已含 IsDirty 检查
        }
    }

    private void OnSave()
    {
        if (ActiveTab == null) return;
        if (SaveFileInternal(ActiveTab))
        {
            ActiveTab.OriginalContent = ActiveTab.Content;
            ActiveTab.IsDirty = false;
            LogService.Instance.AddLog("Editor", $"文件「{ActiveTab.Title}」保存成功", "success");
            _ea.GetEvent<RefreshExplorerEvent>().Publish();
        }
    }

    private void OnNavigateTab(string dir)
    {

        if (Tabs.Count <= 1) return;
        int index = Tabs.IndexOf(ActiveTab);
        if (dir == "Next")
            ActiveTab = Tabs[(index + 1) % Tabs.Count];
        else
            ActiveTab = Tabs[(index - 1 + Tabs.Count) % Tabs.Count];
    }

    private bool SaveFileInternal(ScenarioTabModel tab)
    {
        try
        {
            string path = tab.FilePath;
            string content = tab.Content;

            // 情况 A:系统生成的 JSON 模型 (ScenarioModel/TestScript)
            if (tab.UnderlyingModel != null)
            {
                // 利用 C# 模式匹配动态分发
                switch (tab.UnderlyingModel)
                {
                    case ScenarioModel scenarioModel:
                        scenarioModel.Content = content;
                        _storageService.SaveScenario(scenarioModel);
                        break;
                    case TestScript testScript:
                        testScript.Content = content;
                        _storageService.SaveTestScript(testScript);
                        break;
                    case SkillModel skillModel:
                        skillModel.Content = content;
                        _storageService.SaveSkill(skillModel);
                        break;
                }
            }
            // 情况 B:直接保存原始物理文件
            else if (!string.IsNullOrEmpty(path))
            {
                File.WriteAllText(path, content, Encoding.UTF8);
            }
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存失败: {ex.Message}");
            return false;
        }
    }

    // 实现 Markdown 预览 HTML 生成
    private void GenerateMarkdownPreviewHtml(string markdownContent)
    {
        try
        {
            // 配置 Markdig 管道(支持表格,任务列表等高级语法)
            var pipeline = new MarkdownPipelineBuilder()
                .UseAdvancedExtensions()
                .Build();

            // 只产出正文片段:预览容器的样式由 index.html 统一提供,
            // 避免把整份 <html> 文档塞进 innerHTML 造成样式污染/嵌套文档.
            string bodyHtml = Markdown.ToHtml(markdownContent ?? string.Empty, pipeline);

            _ea.GetEvent<ToggleMonacoPreviewEvent>().Publish(new MonacoPreviewPayload
            {
                IsVisible = true,
                Html = $"<div class='md-preview'>{bodyHtml}</div>"
            });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Editor", $"Markdown 解析失败: {ex.Message}", "error");
        }
    }

    private void GenerateGherkinPreviewHtml(string content)
    {
        var scenario = _scenarioService.Parse(content ?? string.Empty);
        StringBuilder sb = new StringBuilder();

        // 1. 标题头部分
        string title = !string.IsNullOrWhiteSpace(scenario.FeatureName)
            ? scenario.FeatureName
            : !string.IsNullOrWhiteSpace(scenario.Name) ? scenario.Name : "业务场景";

        sb.AppendLine("<div class='scenario-header'>");
        sb.AppendLine($"    <h1>{EscapeHtml(title)}</h1>");
        if (!string.IsNullOrWhiteSpace(scenario.Name))
            sb.AppendLine($"    <p>场景说明: {EscapeHtml(scenario.Name)}</p>");
        sb.AppendLine($"    <hr>");
        sb.AppendLine($"    <div class='scenario-meta'>Generated by AI Test Agent • {DateTime.Now:yyyy-MM-dd HH:mm}</div>");
        sb.AppendLine("</div>");

        // 2. 循环生成步骤
        for (int i = 0; i < scenario.Steps.Count; i++)
        {
            var step = scenario.Steps[i];
            string keyword = step.Keyword.Trim();

            // 映射 CSS 类
            string badgeClass = keyword.ToLower() switch
            {
                "given" => "bg-given",
                "when" => "bg-when",
                "then" => "bg-then",
                _ => "bg-and"
            };

            // 先转义再高亮引号内的参数,避免步骤文本里的 < > & 破坏页面
            string formattedText = System.Text.RegularExpressions.Regex.Replace(
                EscapeHtml(step.Text), "\"(.*?)\"", "<b>\"$1\"</b>");

            // ✅ 关键:注入 data-line 属性,供滚动同步/定位使用
            int editorLineNumber = step.LineNumber;

            sb.AppendLine($"<div class='step-item' data-line='{editorLineNumber}'>");
            sb.AppendLine($"    <span class='step-no'>{(i + 1):D2}</span>");
            sb.AppendLine($"    <span class='badge {badgeClass}'>{keyword}</span>");
            sb.AppendLine($"    <span class='step-text'>{formattedText}</span>");
            sb.AppendLine("</div>");
        }

        // 3. 发布事件,通知 WebView 显示
        _ea.GetEvent<ToggleMonacoPreviewEvent>().Publish(new MonacoPreviewPayload
        {
            IsVisible = true,
            Html = sb.ToString()
        });
    }

    private static string EscapeHtml(string text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private void OnClear()
    {
        if (ActiveTab.UnderlyingModel == null) return;

        var scenarioModel = ActiveTab.UnderlyingModel as ScenarioModel;

        try
        {

            LogService.Instance.AddLog("Scenario", $"场景 [{scenarioModel.Name}] 保存成功", "success");

            _ea.GetEvent<RefreshExplorerEvent>().Publish();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存失败: {ex.Message}");
        }
    }

    /// 实时解析文本为结构化步骤(原始 .feature 文件同样适用:直接写回 ActiveTab.Steps)
    private void ParseGherkinToSteps()
    {
        var tab = ActiveTab;
        if (tab == null || IsExecuting || !IsFeatureTab(tab)) return;

        tab.Steps.Clear();
        if (string.IsNullOrWhiteSpace(RawGherkin))
        {
            tab.StepNumber = 0;
            return;
        }

        var result = _scenarioService.Parse(RawGherkin);

        // 与 UnderlyingModel 共享同一集合(ScenarioTabModel 构造时已指向 sm.Steps),
        // 这里原地增删即可同时更新右侧执行面板和模型.
        foreach (var s in result.Steps)
        {
            tab.Steps.Add(new ScenarioStepModel
            {
                Keyword = s.Keyword,
                Text = s.Text,
                LineNumber = s.LineNumber,
                Status = StepStatus.Pending
            });
        }
        tab.StepNumber = tab.Steps.Count;
    }

    /// 执行:Gherkin 走场景引擎,脚本类文件走终端
    private async Task ExecuteScenarioAsync()
    {
        var tab = ActiveTab;
        if (tab == null) return;

        if (!IsFeatureTab(tab))
        {
            await RunScriptAsync(tab);
            return;
        }

        // 运行前按编辑器最新文本重新解析(原始 .feature 没有 UnderlyingModel 也能跑)
        var parsed = _scenarioService.Parse(tab.Content ?? string.Empty);
        tab.Steps.Clear();
        foreach (var s in parsed.Steps)
        {
            tab.Steps.Add(new ScenarioStepModel
            {
                Keyword = s.Keyword,
                Text = s.Text,
                LineNumber = s.LineNumber,
                Status = StepStatus.Pending
            });
        }

        if (tab.Steps.Count == 0)
        {
            _ea.Notify("Scenario", "未解析到可执行步骤（需要 Given/When/Then/And 行）。", NotificationType.Warning);
            return;
        }

        // 原始 .feature 用临时模型承接执行;步骤集合复用 Tab 的,状态变化实时可见.
        var scenarioModel = tab.UnderlyingModel as ScenarioModel
            ?? new ScenarioModel
            {
                Name = Path.GetFileNameWithoutExtension(tab.FilePath ?? tab.Title ?? string.Empty) is { Length: > 0 } n ? n : "业务场景",
                Content = tab.Content,
                Steps = tab.Steps
            };

        if (!string.IsNullOrWhiteSpace(parsed.FeatureName))
            scenarioModel.FeatureName = parsed.FeatureName;
        if (!string.IsNullOrWhiteSpace(parsed.Name))
            scenarioModel.Name = parsed.Name;

        IsExecuting = true;
        OnOpenLogPanel();

        LogService.Instance.AddLog("Scenario", "开始执行业务场景测试...", "info");

        try
        {
            foreach (var step in scenarioModel.Steps)
            {
                step.Status = StepStatus.Pending;
                step.Log = string.Empty;
            }

            // 调用执行引擎(内部会循环处理步骤,涉及 AI 工具调用和 API 接口执行)
            await _scenarioService.RunScenario(scenarioModel);

            bool allPassed = scenarioModel.Steps.All(s => s.Status == StepStatus.Passed);
            bool anyBlocked = scenarioModel.Steps.Any(s => s.Status == StepStatus.Blocked);
            bool anyFailed = scenarioModel.Steps.Any(s => s.Status == StepStatus.Failed);

            string resultMsg = allPassed
                ? "场景执行完毕，全部通过。"
                : anyBlocked && !anyFailed
                    ? "场景执行结束：部分步骤因缺少浏览器/接口条件被阻塞。"
                    : "场景执行中断，存在失败步骤。";

            _ea.Notify("Scenario", resultMsg,
                allPassed ? NotificationType.Success
                : anyBlocked && !anyFailed ? NotificationType.Warning
                : NotificationType.Error);

            LogService.Instance.AddLog("Scenario", resultMsg,
                allPassed ? "success" : anyFailed ? "error" : "warning");
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("Scenario", $"执行异常: {ex.Message}", "error");
            _ea.Notify("Scenario", $"执行异常: {ex.Message}", NotificationType.Error);
        }
        finally
        {
            IsExecuting = false;
        }
    }

    #endregion

}