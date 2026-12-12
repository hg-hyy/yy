using Core.Events;
using Core.Interfaces;
using Core.Models;
using ICSharpCode.AvalonEdit;
using Markdig;
using Shared.Services;
using Core.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;


namespace EditorModule.ViewModels;


public class AvalonViewModel : BindableBase
{

    private static readonly MarkdownPipeline _pipeline =

        new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    public ObservableCollection<EditorTabModel> OpenTabs { get; } = new();
    public ObservableCollection<int> LineNumbers { get; } = new();

    private CancellationTokenSource? _previewCts;



    // ── 新增字段 ──────────────────────────────────────────
    private IDocumentService _documentService;
    private AiEditProposal _pendingProposal;
    private string _originalContentBeforeEdit; // 用于"拒绝"时还原
    private bool _wasDirtyBeforeEdit;

    /// <summary>本视图是否处于可视树：ScenarioView 与 AvalonView 不能同时响应 AI 编辑请求。</summary>
    private bool _isViewAttached;
    public bool IsViewAttached
    {
        get => _isViewAttached;
        set => SetProperty(ref _isViewAttached, value);
    }

    // ── 新增属性 ──────────────────────────────────────────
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

    // ── 新增命令 ──────────────────────────────────────────
    public DelegateCommand AcceptAiEditCommand { get; private set; }
    public DelegateCommand RejectAiEditCommand { get; private set; }


    public DelegateCommand NewTempFileCommand { get; }
    public DelegateCommand<string> CloseBatchCommand { get; }

    public DelegateCommand<TextEditor> RunCodeCommand { get; }
    public DelegateCommand<TextEditor> AskAiCommand { get; }
    public DelegateCommand FormatDocumentCommand { get; }

    public DelegateCommand SaveCommand { get; }

    public DelegateCommand SplitViewCommand { get; }
    public DelegateCommand ToggleWordWrapCommand { get; }
    public DelegateCommand<EditorTabModel> CloseTabCommand { get; }


    public DelegateCommand<object> KeyDownCommand { get; }


    private readonly IRegionManager _regionManager;

    private readonly IEventAggregator _ea;

    private IStorageService _storageService;

    private IPromptService _promptService;

    public AvalonViewModel(IEventAggregator eventAggregator,
        IRegionManager regionManager,
        IStorageService storageService,
        IDocumentService documentService,
        IPromptService promptService)
    {
        _ea = eventAggregator;

        _regionManager = regionManager;

        _storageService = storageService;

        _promptService = promptService;

        _documentService = documentService;


        NewTempFileCommand = new DelegateCommand(() =>
        {
            var newTab = new EditorTabModel
            {
                Title = $"Untitled-{OpenTabs.Count + 1}.md",
                Content = "# 这是一级标题",
                IsDirty = true,
                FilePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.md")
            };
            OpenTabs.Add(newTab);
            ActiveTab = newTab;
        });

        CloseBatchCommand = new DelegateCommand<string>(OnCloseBatch);

        CloseTabCommand = new DelegateCommand<EditorTabModel>(OnCloseTab);

        SaveCommand = new DelegateCommand(OnSave);

        ToggleWordWrapCommand = new DelegateCommand(() => WordWrap = !WordWrap);

        KeyDownCommand = new DelegateCommand<object>(OnKeyDown);

        SplitViewCommand = new DelegateCommand(() =>
        {
            IsSplitView = !IsSplitView;

            if (!IsSplitView)
            {
                // 隐藏预览：仅记录宽度并将宽度设为 0，不移除 View
                LastMdWidth = MdPanelWidth.Value > 0 ? MdPanelWidth.Value : 400;
                MdPanelWidth = new GridLength(3);
                _isMdOpen = false;
            }
            else
            {
                // 显示预览
                if (LastMdWidth <= 0) LastMdWidth = 400;
                MdPanelWidth = new GridLength(LastMdWidth);

                // 第一次显示时才触发导航，之后只管显示
                if (!_mdRegionLoaded)
                {
                    EnsureMdRegionLoaded();
                }
                else
                {
                    RefreshPreview(ActiveContent);
                }
                _isMdOpen = true;
            }
        });


        _ea.GetEvent<OpenFileInEditorEvent>().Subscribe(param =>
        {
            if (param is string path)
                OpenFileFromPath(path);
            else if (param is WebViewNavParams<object> navParam)
                OpenFileFromModel(navParam);
        }, ThreadOption.UIThread);


        _ea.GetEvent<SplitterDragCompletedEvent>().Subscribe(
            OnSplitterDragCompleted,
            ThreadOption.UIThread);


        _ea.GetEvent<NavigateTabEvent>().Subscribe(OnNavigateTab);


        // 这里的 parameter 就是 XAML 传过来的 TextEditor 对象
        RunCodeCommand = new DelegateCommand<TextEditor>(OnRunCode, (editor) => HasSelection)
            .ObservesCanExecute(() => HasSelection);

        AskAiCommand = new DelegateCommand<TextEditor>(OnAskAi, (editor) => HasSelection)
            .ObservesCanExecute(() => HasSelection);

        FormatDocumentCommand = new DelegateCommand(() =>
        {
            // 直接操作绑定的 Document 对象，不需要 Editor 对象
            var text = ActiveContent;
            ActiveContent = text.Trim(); // 简单的例子
        });

        // ✅ 接受 AI 修改：把 proposed 内容写入编辑器
        AcceptAiEditCommand = new DelegateCommand(() =>
        {
            if (_pendingProposal == null) return;

            // 直接写入 ActiveContent，AvalonEdit 双向绑定会同步到编辑器
            _isSuppressingDirty = false;
            ActiveContent = _pendingProposal.ProposedContent;
            if (ActiveTab != null)
            {
                ActiveTab.Content = _pendingProposal.ProposedContent;
                ActiveTab.IsDirty = true;
            }

            _documentService.UpdateActiveContent(_pendingProposal.ProposedContent);

            LogService.Instance.AddLog("AiEdit", "已接受 AI 修改，记得保存", "success");

            IsReviewingAiEdit = false;
            _pendingProposal = null;
            _originalContentBeforeEdit = null;
            _wasDirtyBeforeEdit = false;
        });

        // ✅ 拒绝 AI 修改：还原到修改前的内容
        RejectAiEditCommand = new DelegateCommand(() =>
        {
            if (!string.IsNullOrEmpty(_originalContentBeforeEdit))
            {
                _isSuppressingDirty = true;
                ActiveContent = _originalContentBeforeEdit;
                if (ActiveTab != null)
                {
                    ActiveTab.Content = _originalContentBeforeEdit;
                    ActiveTab.IsDirty = _wasDirtyBeforeEdit; // 还原打开提案前的脏状态
                }
                _isSuppressingDirty = false;

                _documentService.UpdateActiveContent(_originalContentBeforeEdit);
            }

            LogService.Instance.AddLog("AiEdit", "已拒绝 AI 修改", "info");

            IsReviewingAiEdit = false;
            _pendingProposal = null;
            _originalContentBeforeEdit = null;
            _wasDirtyBeforeEdit = false;
        });

        // ✅ 监听来自 ChatPanel 的 AI 编辑请求（仅本视图可见时接管）
        _ea.GetEvent<AiEditRequestEvent>().Subscribe(req =>
        {
            if (!IsViewAttached || ActiveTab == null) return;

            // 填充当前文档上下文，再转发给 ChatPanelViewModel 处理
            req.CurrentContent = ActiveTab.Content;
            req.Language = ActiveTab.Language.ToLower();
            req.FilePath = ActiveTab.FilePath;

            _ea.GetEvent<AiEditRequestWithContentEvent>().Publish(req);
        });

        // ✅ 接收 AI 返回的提案，在 AvalonEdit 里展示（无 Monaco Diff，直接预览新内容）
        _ea.GetEvent<AiEditProposalEvent>().Subscribe(proposal =>
        {
            if (!IsViewAttached || ActiveTab == null) return;

            _pendingProposal = proposal;
            _originalContentBeforeEdit = ActiveTab.Content; // 记录原始内容用于还原
            _wasDirtyBeforeEdit = ActiveTab.IsDirty;

            // 计算行数差异用于显示统计
            var oldLines = proposal.OriginalContent.Split('\n');
            var newLines = proposal.ProposedContent.Split('\n');
            int added = newLines.Length - oldLines.Length;

            // 直接把新内容写入编辑器供用户对比（用户可通过接受/拒绝决定）
            _isSuppressingDirty = true;
            ActiveContent = proposal.ProposedContent;
            _isSuppressingDirty = false;

            AiEditSummary = proposal.Summary ?? "AI 已完成修改";
            AiEditStats = added >= 0 ? $"+{added} 行" : $"{added} 行";

            IsReviewingAiEdit = true;

            LogService.Instance.AddLog("AiEdit", "AI 提案已加载到编辑器，请确认", "info");
        }, ThreadOption.UIThread);



    }

    private void OnNavigateTab(string dir)
    {

        if (OpenTabs.Count <= 1) return;
        int index = OpenTabs.IndexOf(ActiveTab);
        if (dir == "Next")
            ActiveTab = OpenTabs[(index + 1) % OpenTabs.Count];
        else
            ActiveTab = OpenTabs[(index - 1 + OpenTabs.Count) % OpenTabs.Count];
    }
    private void OnCloseBatch(string type)
    {
        if (ActiveTab == null && type != "All") return;

        var currentTabs = OpenTabs.ToList();
        var currentIndex = OpenTabs.IndexOf(ActiveTab);

        IEnumerable<EditorTabModel> targets = type switch
        {
            "All" => currentTabs,
            "Others" => currentTabs.Where(t => t != ActiveTab),
            "Right" => currentTabs.Skip(currentIndex + 1),
            "Left" => currentTabs.Take(currentIndex),
            _ => Enumerable.Empty<EditorTabModel>()
        };

        foreach (var tab in targets.ToList())
        {
            OnCloseTab(tab); // 内部已含 IsDirty 检查
        }
    }


    private void OnCloseTab(EditorTabModel tab)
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
        int index = OpenTabs.IndexOf(tab);
        bool wasActive = (tab == ActiveTab);
        OpenTabs.Remove(tab);

        // 3. 焦点切换逻辑
        if (wasActive)
        {
            if (OpenTabs.Count > 0)
            {
                // 还有剩余 Tab，切到临近的一个
                ActiveTab = OpenTabs[Math.Max(0, index - 1)];
            }
            else
            {
                // 【关键】：最后一个关掉了，显式设为 null 触发上面的清理逻辑
                ActiveTab = null;
            }
        }
    }




    private void OnRunCode(TextEditor editor)
    {
        if (editor == null) return;

        // 获取选中的文本
        string selectedText = editor.SelectedText;

        if (string.IsNullOrEmpty(selectedText))
        {

            LogService.Instance.AddLog("EditorViewModel", $@"选中了{selectedText}");
        }

        LogService.Instance.AddLog("EditorViewModel", $@"未选中{selectedText}");
    }

    private void OnAskAi(TextEditor editor)
    {
        if (editor == null) return;

        // 获取选中的文本
        string selectedText = editor.SelectedText;

        if (!string.IsNullOrEmpty(selectedText))
        {
            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();

            _ea.GetEvent<AskAiEvent>().Publish(selectedText);

            LogService.Instance.AddLog("EditorViewModel", $@"选中 {selectedText} 发送给 AI 助手");
        }

    }



    private void PublishStatus()
    {
        // 如果没有打开的标签页，发布一个“空状态”的信息
        _ea.GetEvent<StatusBarEvent>().Publish(new StatusBarInfo
        {
            // 如果 ActiveTab 为空，提供默认显示值
            Cursor = ActiveTab != null ? CursorInfo : "",
            Encoding = ActiveTab?.Encoding ?? "UTF-8",
            Language = ActiveTab?.Language ?? "Plain Text",
            Selection = SelectionInfo,
            // 核心修复：使用 ?. 并提供默认值 false
            IsDirty = ActiveTab?.IsDirty ?? false,
            HasDocument = ActiveTab != null
        });
    }


    private void OnKeyDown(object obj)
    {
        if (obj is KeyEventArgs e && e.Source is TextBox tb)
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SaveCommand.Execute();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Tab)
            {
                int pos = tb.CaretIndex;
                tb.Text = tb.Text.Insert(pos, "    ");
                tb.CaretIndex = pos + 4;
                e.Handled = true;
            }
        }
    }


    public List<string> FontSizes { get; } = new()
    {
        "10","11","12", "13", "14", "15","16","17","18","19","20","21","22","23","24"
    };

    private string _fontSize = "12";
    public string FontSize
    {
        get => _fontSize;
        set
        {
            if (SetProperty(ref _fontSize, value) && value != null)
            {
                SFontSize = value;
            }

        }

    }

    private string _sfontSize;
    public string SFontSize
    {
        get => _sfontSize;
        set
        {
            if (SetProperty(ref _sfontSize, value) && value != null)
            {
                FontSize = value;
            }
        }
    }

    private bool _wordWrap = true;
    public bool WordWrap
    {
        get => _wordWrap;
        set => SetProperty(ref _wordWrap, value);
    }


    private string _cursorInfo;
    public string CursorInfo
    {
        get => _cursorInfo;
        set
        {
            if (SetProperty(ref _cursorInfo, value))
            {

                PublishStatus();
            }

        }
    }


    private string _selectionInfo;
    public string SelectionInfo
    {
        get => _selectionInfo;
        set => SetProperty(ref _selectionInfo, value);
    }


    // 在 ViewModel 中
    private bool _hasSelection;
    public bool HasSelection
    {
        get => _hasSelection;
        set => SetProperty(ref _hasSelection, value);
    }


    private double _verticalOffset;

    public double VerticalOffset
    {
        get => _verticalOffset;
        set => SetProperty(ref _verticalOffset, value);
    }

    private bool _isMdOpen = false;
    private void OnSplitterDragCompleted(SplitterDragCompletedPayload payload)
    {
        switch (payload.Target)
        {
            case "Md":
                LastMdWidth = payload.Size;
                _isMdOpen = true;
                break;
        }
    }


    private double _lastMdWidth;

    public double LastMdWidth
    {
        get => _lastMdWidth;
        set
        {
            SetProperty(ref _lastMdWidth, value);

        }
    }


    private GridLength _mdPanelWidth = new GridLength(0);

    public GridLength MdPanelWidth
    {
        get => _mdPanelWidth;
        set
        {
            SetProperty(ref _mdPanelWidth, value);

        }
    }


    private string _activeContent;
    public string ActiveContent
    {
        get => _activeContent;
        set
        {
            if (SetProperty(ref _activeContent, value))
            {
                // 只有当有活动的 Tab 时，才同步内容并标记为“脏数据”
                if (ActiveTab != null && !_isSuppressingDirty) // 只有非静默模式才算修改
                {
                    ActiveTab.Content = value;

                    if (!ActiveTab.IsDirty) ActiveTab.IsDirty = true; // 触发 Tab 上的圆点
                    //this.IsDirty = true;

                    // ✅ 同步给 DocumentService
                    _documentService.UpdateActiveContent(value);
                }

                UpdatePreviewWithDebounce();

            }
        }
    }

    private bool _isSuppressingDirty = false; // 加把锁

    private EditorTabModel _activeTab;

    public EditorTabModel ActiveTab
    {
        get => _activeTab;
        set
        {
            // 解除旧 Tab 的激活状态
            if (_activeTab != null) _activeTab.IsActive = false;

            if (SetProperty(ref _activeTab, value))
            {

                // 切换 Tab 时丢弃未决的 AI 提案，避免把旧 Diff 回执套到新文档上
                if (IsReviewingAiEdit)
                {
                    IsReviewingAiEdit = false;
                    _pendingProposal = null;
                    _originalContentBeforeEdit = null;
                    _wasDirtyBeforeEdit = false;
                }

                // ✅ 通知 DocumentService
                _ea.GetEvent<EditorTabChangedEvent>().Publish(value);
                if (value != null)
                {
                    // --- 情况 A：切换到了一个有效的 Tab ---
                    _isSuppressingDirty = true; // 开启静默模式，防止加载内容触发 IsDirty

                    value.IsActive = true;
                    ActiveContent = value.Content;

                    //PublishStatus();


                    // 重置脏检查状态
                    //this.IsDirty = value.IsDirty;


                    _isSuppressingDirty = false;

                    // 如果开启了预览，刷新预览
                    if (IsSplitView) RefreshPreview(value.Content);
                }
                else
                {
                    // --- 情况 B：【核心修复】关闭了最后一个 Tab，value 为 null ---
                    // 1. 清空编辑器文本
                    ActiveContent = string.Empty;
                    //RaisePropertyChanged(nameof(ActiveContent));

                    // 2. 清空预览 HTML（这会通知 WebView2/WebBrowser 变白）
                    PreviewHtml = string.Empty;
                    // 如果使用事件通知 WebView2，也在这里发布
                    _ea.GetEvent<WebViewMarkdownEvent>().Publish(string.Empty);

                    // 3. 清空行号
                    LineNumbers.Clear();

                    // 4. 重置状态栏信息
                    CursorPosition = "行 1, 列 1";
                    //IsDirty = false;

                    // 5. 通知语言显示为 Empty
                    //RaisePropertyChanged(nameof(ActiveLanguage));
                    PublishStatus();

                }
            }
        }
    }


    private string _previewHtml = "";
    public string PreviewHtml
    {
        get => _previewHtml;
        private set => SetProperty(ref _previewHtml, value);
    }

    private string _cursorPosition = "行 1, 列 1";
    public string CursorPosition
    {
        get => _cursorPosition;
        set => SetProperty(ref _cursorPosition, value);
    }


    private bool _isSplitView = false;
    public bool IsSplitView
    {
        get => _isSplitView;
        set
        {
            if (SetProperty(ref _isSplitView, value))
            {
                if (value) RefreshPreview(ActiveContent);
            }
        }
    }


    private bool _mdRegionLoaded;

    private void EnsureMdRegionLoaded()
    {
        if (_mdRegionLoaded)
        {
            RefreshPreview(ActiveContent);
            return;
        }

        _regionManager.RequestNavigate("MdPanelRegion", "HtmlView", r =>
        {
            if (r.Success == true)
            {
                _mdRegionLoaded = true;

                Application.Current.Dispatcher.InvokeAsync(async () =>
                {
                    await Task.Delay(300);

                    RefreshPreview(ActiveContent);

                }, System.Windows.Threading.DispatcherPriority.Background);
            }
        });
    }

    private async void UpdatePreviewWithDebounce()
    {
        if (!IsSplitView) return;

        // 取消上一次还没开始的渲染任务
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();

        try
        {
            // 等待 300 毫秒
            await Task.Delay(300, _previewCts.Token);

            // 执行渲染
            RefreshPreview(_activeContent);
        }
        catch (TaskCanceledException) { /* 任务被取消，忽略 */ }
    }

    private void OpenFileFromModel(WebViewNavParams<object> navParam)
    {
        string title = "";
        string content = "";
        string filePath = "";
        int step = 0;

        if (navParam.Model is TestPlan plan)
        {
            title = plan.Name;
            content = plan.Content;
            filePath = plan.FilePath;
            step = 2;
        }
        else if (navParam.Model is TestReport report)
        {
            title = report.Name;
            content = report.Content;
            filePath = report.FilePath;
            step = 5;
        }

        // 检查是否已在 Tab 中
        var existing = OpenTabs.FirstOrDefault(t => t.Title == title);
        if (existing != null) { ActiveTab = existing; return; }

        var tab = new EditorTabModel
        {
            Title = title,
            Content = content,
            FilePath = filePath,
            UnderlyingModel = navParam.Model,
            StepNumber = step,
            IsDirty = false
        };

        OpenTabs.Add(tab);
        ActiveTab = tab;
    }

    private void OnSave()
    {
        if (ActiveTab == null) return;

        try
        {
            // 核心修复 4：保存时必须拿最新的 ActiveContent，而不是旧的 ActiveTab.Content
            string textToSave = ActiveContent;

            if (ActiveTab.UnderlyingModel != null)
            {
                // 保存回数据库对象 (TestPlan/TestReport)
                dynamic model = ActiveTab.UnderlyingModel;
                model.Content = textToSave;
                // 假设你有通用的存储分发
                if (model is TestPlan p) _storageService.SaveTestPlan(p);
                else if (model is TestReport r) _storageService.SaveTestReport(r);
            }
            else
            {

                // 保存回物理文件
                File.WriteAllText(ActiveTab.FilePath, textToSave, Encoding.UTF8);

                _promptService.ReloadPrompt();
            }

            // 核心修复 5：重置状态，圆点消失
            ActiveTab.IsDirty = false;
            //this.IsDirty = false;

            LogService.Instance.AddLog("Editor", $"文件保存成功: {ActiveTab.Title}", "success");
        }
        catch (Exception ex)
        {
            MessageBox.Show("文件保存失败: " + ex.Message);
        }
    }

    // 核心业务方法：执行真正的物理保存
    private bool SaveFileInternal(EditorTabModel tab)
    {
        if (tab == null) return false;

        try
        {
            // 1. 获取要保存的内容
            string contentToSave = tab.Content;

            // 2. 情况 A：如果是系统内的逻辑模型 (TestPlan / TestReport)
            if (tab.UnderlyingModel != null)
            {
                if (tab.UnderlyingModel is TestPlan plan)
                {
                    plan.Content = contentToSave;
                    _storageService.SaveTestPlan(plan);
                }
                else if (tab.UnderlyingModel is TestReport report)
                {
                    report.Content = contentToSave;
                    _storageService.SaveTestReport(report);
                }
                else if (tab.UnderlyingModel is PRDocument doc)
                {
                    doc.Content = contentToSave;
                    _storageService.SavePRDocument(doc);
                }
            }
            // 3. 情况 B：如果是外部打开的普通物理文件
            else if (!string.IsNullOrEmpty(tab.FilePath))
            {
                File.WriteAllText(tab.FilePath, contentToSave, System.Text.Encoding.UTF8);
            }

            // 4. 重置状态
            tab.IsDirty = false;
            //if (tab == ActiveTab) this.IsDirty = false;

            LogService.Instance.AddLog("Editor", $"文件已保存: {tab.Title}", "success");
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"文件保存失败: {ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    // 原有的物理文件打开逻辑保留，用于处理外部 MD/Txt
    public void OpenFileFromPath(string filePath)
    {
        string title = "";
        string content = "";
        int step = 0;

        // 检查是否已在 Tab 中
        var existing = OpenTabs.FirstOrDefault(t => t.FilePath == filePath);
        if (existing != null) { ActiveTab = existing; return; }

        title = Path.GetFileNameWithoutExtension(filePath);
        content = File.ReadAllText(filePath);


        var tab = new EditorTabModel
        {
            Title = title,
            Content = content,
            FilePath = filePath,
            StepNumber = step,
            IsDirty = false
        };

        OpenTabs.Add(tab);
        ActiveTab = tab;
    }

    private void RefreshPreview(string markdown)
    {
        if (!IsSplitView) return;
        if (string.IsNullOrEmpty(markdown))
        {
            _ea.GetEvent<WebViewMarkdownEvent>().Publish(string.Empty);
            return;
        }

        try
        {
            // 只发布正文片段：HtmlView 的文档外壳负责样式与滚动脚本，
            // 避免每次输入都 NavigateToString 重置滚动条。
            string body = Markdown.ToHtml(markdown, _pipeline);
            _ea.GetEvent<WebViewMarkdownEvent>().Publish(body);
        }
        catch (Exception ex)
        {
            _ea.GetEvent<WebViewMarkdownEvent>().Publish(
                $"<p style='color:#f44747'>渲染失败: {System.Net.WebUtility.HtmlEncode(ex.Message)}</p>");
        }
    }
}
