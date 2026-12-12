using Core.Events;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Shared.Services;
using Core.Services;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Tools.Services;

namespace EditorModule.Views;

public partial class MonacoView : UserControl, INavigationAware, IDisposable
{
    public enum WebViewMode { None, Monaco, Markdown, Pdf }
    private bool _webView2Initialized = false;
    private bool _isJsReady = false;
    private string _cachedText = "";
    private string _cachedLang = "plaintext";
    private int _cachedFontSize = 14;
    // SET_CONTENT 已发出、JS 尚未确认落地的窗口内，丢弃旧文档残留的 CHANGED
    private bool _awaitingApplyAck;
    private DateTime _applyRequestUtc;
    private WebViewMode _currentMode = WebViewMode.None;
    private IEventAggregator _ea;
    private string _pendingFilePath = "";

    #region ctor
    public MonacoView(IEventAggregator eventAggregator)
    {
        InitializeComponent();

        _ea = eventAggregator;

        this.Loaded += MonacoWebView2_Loaded;

        _ea.GetEvent<WebViewSizeEvent>().Subscribe(SetFontSize);


        // 注意：不在这里直接推送 SelectScenarioEvent 的 Content。
        // ScenarioViewModel 会按 Tab 状态推送内容；此处再推一份会用资源树中的
        // 旧快照覆盖编辑器，已打开且未保存的修改会静默丢失。

        _ea.GetEvent<ToggleMonacoLangueEvent>().Subscribe(lang =>
        {
            _cachedLang = lang;
            if (_isJsReady && MonacoWebView2.CoreWebView2 != null)
                SendJsonToJs("SET_LANGUAGE", lang);
        });

        _ea.GetEvent<ToggleMonacoPreviewEvent>().Subscribe(payload =>
        {
            if (_isJsReady && MonacoWebView2.CoreWebView2 != null)
            {
                var msg = new { type = "TOGGLE_PREVIEW", visible = payload.IsVisible, html = payload.Html };
                MonacoWebView2.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(msg));
            }
        });


        _ea.GetEvent<MonacoTransferTextEvent>().Subscribe(text =>
        {
            //LogService.Instance.AddLog("Debug", $"MonacoTransferTextEvent received: len={text?.Length}, isJsReady={_isJsReady}, mode={_currentMode}", "info");
            _cachedText = text;
            if (_isJsReady && _currentMode == WebViewMode.Monaco)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    //LogService.Instance.AddLog("Debug", $"Sending SET_CONTENT to JS: len={text?.Length}", "info");

                    //            // ✅ 防止 JSON 指令被当作内容写入
                    //            if (text != null && text.TrimStart().StartsWith("{"))
                    //            {
                    //                // 这是一条指令，走 PostWebMessageAsJson 而不是 SET_CONTENT
                    //                // 但正确做法是不要通过这个事件发指令，此处只做防护
                    //                return;
                    //            }
                    MonacoWebView2.CoreWebView2.PostWebMessageAsJson(
                        JsonConvert.SerializeObject(new { type = "CLEAR_DIFF" }));
                    SendJsonToJs("SET_CONTENT", text);
                });
            }
        });





        _ea.GetEvent<AiCompleteResultEvent>().Subscribe(result =>
        {
            if (!_isJsReady || MonacoWebView2.CoreWebView2 == null) return;

            Dispatcher.InvokeAsync(() =>
            {
                if (result.IsStream && !result.IsDone)
                {
                    // 流式：逐 token 追加（转义处理很重要）
                    string escaped = JsonConvert.SerializeObject(result.Suggestion);
                    MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
                        $"window.__appendAiToken({escaped});");
                }
                else if (result.IsStream && result.IsDone)
                {
                    MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
                        "window.__flushAiCompletion();");
                }
                else if (result.IsDone && string.IsNullOrEmpty(result.Suggestion))
                {
                    // 取消/清空：明确让 Monaco 收起幽灵补全并丢弃流式残留
                    MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
                        "window.__cancelAiCompletion();");
                }
                else
                {
                    // 非流式：一次性推送
                    string escaped = JsonConvert.SerializeObject(result.Suggestion);
                    MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
                        $"window.__resolveAiCompletion({escaped});");
                }
            });
        });

        _ea.GetEvent<SendAiEditToMonacoEvent>().Subscribe(proposal =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isJsReady) return;
                var msg = new
                {
                    type = "AI_SHOW_EDIT",
                    original = proposal.OriginalContent,
                    proposed = proposal.ProposedContent
                };
                MonacoWebView2.CoreWebView2.PostWebMessageAsJson(
                    JsonConvert.SerializeObject(msg));
            });
        });

        _ea.GetEvent<AiEditCommandEvent>().Subscribe(cmd =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isJsReady) return;
                var msg = new { type = cmd == "accept" ? "AI_ACCEPT_EDIT" : "AI_REJECT_EDIT" };
                MonacoWebView2.CoreWebView2.PostWebMessageAsJson(
                    JsonConvert.SerializeObject(msg));
            });
        });

        // 切 Tab 时放弃残留的 AI Diff（只清装饰，不触碰内容），避免审阅态卡死后续内容同步
        _ea.GetEvent<ClearAiEditDiffEvent>().Subscribe(() =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (!_isJsReady || MonacoWebView2.CoreWebView2 == null) return;
                MonacoWebView2.CoreWebView2.PostWebMessageAsJson(
                    JsonConvert.SerializeObject(new { type = "CLEAR_DIFF" }));
            });
        });

    }

    private async void MonacoWebView2_Loaded(object sender, RoutedEventArgs e)
    {
        if (_webView2Initialized) return;

        try
        {
            await WebView2Service.InitializeControlAsync(MonacoWebView2);
            //await MonacoWebView2.EnsureCoreWebView2Async();


            if (MonacoWebView2.CoreWebView2 == null)
            {
                var env = await WebView2Service.GetEditorEnvironmentAsync();
                await MonacoWebView2.EnsureCoreWebView2Async(env);
            }
            if (MonacoWebView2.CoreWebView2 == null) return;

            _webView2Initialized = true;

            MonacoWebView2.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            MonacoWebView2.CoreWebView2.ContextMenuRequested += CoreWebView2_ContextMenuRequested;
            MonacoWebView2.CoreWebView2.Settings.AreDevToolsEnabled = true;

            if (_currentMode == WebViewMode.None || _currentMode == WebViewMode.Monaco)
            {
                await NavigateToMonaco();
            }
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("MonacoView", $"WebView2 初始化失败: {ex.Message}", "error");
        }
    }


    private async Task NavigateToMonaco()
    {
        string folderPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
        MonacoWebView2.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "monaco-app", folderPath, CoreWebView2HostResourceAccessKind.Allow);

        _currentMode = WebViewMode.Monaco;
        MonacoWebView2.CoreWebView2.Navigate("http://monaco-app/index.html");
    }

    #endregion

    #region Monaco

    private void OnWebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        using var doc = JsonDocument.Parse(args.WebMessageAsJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("type", out var typeProp)) return;
        string type = typeProp.GetString();

        if (type == "READY")
        {
            // ✅ 只有当前是 Monaco 模式才处理 READY，避免 PDF/Markdown 页面的误触发
            if (_currentMode != WebViewMode.Monaco) return;

            _isJsReady = true;
            if (!string.IsNullOrEmpty(_pendingFilePath))
            {
                _ea.GetEvent<OpenRawFileEvent>().Publish(_pendingFilePath);
                _pendingFilePath = null;
            }
            if (!string.IsNullOrEmpty(_cachedLang))
                SendJsonToJs("SET_LANGUAGE", _cachedLang);
            if (!string.IsNullOrEmpty(_cachedText))
                SendJsonToJs("SET_CONTENT", _cachedText);

            // ★ 通知 ViewModel：Monaco 已就绪 → 回推「当前 Tab 内容」。
            //   解决时序竞态：若内容在 MonacoView 创建之前就已推送（一次性事件），
            //   此处补发一次，保证编辑器不会停留在空白。
            _ea.GetEvent<MonacoReadyEvent>().Publish();

            // 回推宿主缓存的字号（不要硬编码 14，否则用户设置的字号每次就绪都被覆盖）
            SetFontSize(_cachedFontSize);
        }
        else if (type == "ASK_AI")
        {
            string selectedText = root.GetProperty("value").GetString();
            _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
            _ea.GetEvent<AskAiEvent>().Publish($"对以下内容提供建议或解释：\n\n{selectedText}");
        }
        else if (type == "RUN")
        {
            string code = root.GetProperty("value").GetString();
            _ea.GetEvent<RunTerminalCommandEvent>().Publish(code);
        }
        else if (type == "RUN_FILE")
        {
            _ea.GetEvent<RunFileCommandEvent>().Publish();
        }
        else if (type == "CHANGED")
        {
            string content = root.GetProperty("value").GetString();

            // 内容推送确认前到达的 CHANGED 来自上一个文档（或推送自身的回显），丢弃；
            // 超过 1 秒仍未收到确认（页面导航等）则恢复同步，避免编辑永远不同步。
            if (_awaitingApplyAck)
            {
                if ((DateTime.UtcNow - _applyRequestUtc).TotalMilliseconds < 1000) return;
                _awaitingApplyAck = false;
            }

            _cachedText = content ?? ""; // 缓存最新内容，Tab 切回 Monaco 时不会用旧文本覆盖
            _ea.GetEvent<MonacoTextChangedEvent>().Publish(content);
        }
        else if (type == "CONTENT_APPLIED")
        {
            _awaitingApplyAck = false;
        }
        else if (type == "FontSizeChanged")
        {
            if (root.TryGetProperty("newSize", out var sizeProp))
            {
                // 先转成 double 再转 int，防止 JSON 格式不匹配
                int size = (int)Math.Round(sizeProp.GetDouble());
                _ea.GetEvent<MonacoFontsizeChangedEvent>().Publish(size);
            }
        }
        else if (type == "AI_COMPLETE_REQUEST")
        {
            var request = new AiCompleteRequest
            {
                TextUntilCursor = root.GetProperty("value").GetString(),
                FullText = root.GetProperty("fullText").GetString(),
                Language = root.GetProperty("language").GetString(),
                Line = root.GetProperty("line").GetInt32(),
                Col = root.GetProperty("col").GetInt32()
            };
            _ea.GetEvent<AiCompleteRequestEvent>().Publish(request);
        }
        else if (type == "AI_EDIT_DIFF_READY")
        {
            int added = root.GetProperty("addedCount").GetInt32();
            int removed = root.GetProperty("removedCount").GetInt32();
            // ✅ UI 线程发布，ScenarioViewModel 里的 IsReviewingAiEdit = true 才能更新 binding
            Dispatcher.InvokeAsync(() =>
                _ea.GetEvent<AiEditProposalReadyEvent>().Publish(
                    new AiEditProposalReady { AddedLines = added, RemovedLines = removed }));
        }
        else if (type == "AI_EDIT_ACCEPTED")
        {
            string finalContent = root.GetProperty("value").GetString();
            // ✅ 必须在 UI 线程发布，否则 ScenarioViewModel 里 ActiveTab.Content 赋值会静默失败
            Dispatcher.InvokeAsync(() =>
            {
                _ea.GetEvent<AiEditDecisionEvent>().Publish(
                    new AiEditDecision { Accepted = true, FinalContent = finalContent });
            });
        }
        else if (type == "AI_EDIT_REJECTED")
        {
            Dispatcher.InvokeAsync(() =>
            {
                _ea.GetEvent<AiEditDecisionEvent>().Publish(
                    new AiEditDecision { Accepted = false });
            });
        }
    }

    public void SendAiEditProposal(AiEditProposal proposal)
    {
        if (!_isJsReady) return;
        var msg = new
        {
            type = "AI_SHOW_EDIT",
            original = proposal.OriginalContent,
            proposed = proposal.ProposedContent
        };
        Dispatcher.InvokeAsync(() =>
            MonacoWebView2.CoreWebView2.PostWebMessageAsJson(
                JsonConvert.SerializeObject(msg)));
    }

    public void SendAiEditDecision(bool accepted)
    {
        if (!_isJsReady) return;
        var msg = new { type = accepted ? "AI_ACCEPT_EDIT" : "AI_REJECT_EDIT" };
        Dispatcher.InvokeAsync(() =>
            MonacoWebView2.CoreWebView2.PostWebMessageAsJson(
                JsonConvert.SerializeObject(msg)));
    }


    private void SendJsonToJs(string type, string value, bool visible = false, string html = "")
    {
        if (type == "SET_CONTENT")
        {
            _awaitingApplyAck = true;
            _applyRequestUtc = DateTime.UtcNow;
        }

        var msg = new { type, value, visible, html };
        MonacoWebView2.CoreWebView2.PostWebMessageAsJson(JsonConvert.SerializeObject(msg));
    }

    private async Task EnsureMode(WebViewMode targetMode)
    {
        if (_currentMode == targetMode) return;

        //await MonacoWebView2.EnsureCoreWebView2Async();
        if (MonacoWebView2.CoreWebView2 == null)
        {
            var env = await WebView2Service.GetEditorEnvironmentAsync();
            await MonacoWebView2.EnsureCoreWebView2Async(env);
        }

        if (_currentMode == WebViewMode.Monaco)
        {
            _isJsReady = false;
            // ✅ 用 TaskCompletionSource 等待导航真正完成，不用不可靠的 Task.Delay
            var tcs = new TaskCompletionSource<bool>();
            void Handler(object s, CoreWebView2NavigationCompletedEventArgs ev)
            {
                MonacoWebView2.CoreWebView2.NavigationCompleted -= Handler;
                tcs.TrySetResult(true);
            }
            MonacoWebView2.CoreWebView2.NavigationCompleted += Handler;
            //MainWebView2.CoreWebView2.Navigate("about:blank");
            await tcs.Task;
        }

        _currentMode = targetMode;
    }

    private async Task LoadMonacoEditor(string initialText)
    {
        await EnsureMode(WebViewMode.Monaco);

        if (!MonacoWebView2.Source.ToString().Contains("monaco-app"))
        {
            _cachedText = initialText;
            await NavigateToMonaco();
        }
        else
        {
            SendJsonToJs("SET_CONTENT", initialText);
        }
    }

    public async void SetFontSize111(int size)
    {
        await MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
            $"window.editor.updateOptions({{ fontSize: {size} }});");
    }


    public async void SetFontSize(int size)
    {
        _cachedFontSize = size;
        if (!_isJsReady || MonacoWebView2.CoreWebView2 == null) return;

        // 用JS的setFontSize而不是直接updateOptions，走统一入口
        await MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
            $"window.setFontSize({size});");
    }



    public async void ToggleTheme(bool isDark)
    {
        string theme = isDark ? "myVsCodeDark" : "vs";
        await MonacoWebView2.CoreWebView2.ExecuteScriptAsync(
            $"monaco.editor.setTheme('{theme}');");
    }

    private void CoreWebView2_ContextMenuRequested(object? sender,
        CoreWebView2ContextMenuRequestedEventArgs e)
    {
        // ★ 2026-10-20：统一走 WebView2Service.TryInsertAskAiMenuItem ——
        //   SelectionText 裸访问在右键目标非文本/时序异常时抛 COMException
        //   0x8000000E(E_UNEXPECTED)（HtmlView 显示截图时必现，已崩过）；
        //   共享助手 fail-safe，异常不再逃出事件处理器。
        WebView2Service.TryInsertAskAiMenuItem(
            e, MonacoWebView2.CoreWebView2, AskAiAboutSelection);
    }

    private void AskAiAboutSelection(string selectedText)
    {
        _ea.GetEvent<OpenAiChatPanelEvent>().Publish();
        _ea.GetEvent<AskAiEvent>().Publish($"解释这些内容，并给出建议：\n\n{selectedText}");
    }

    #endregion

    #region 导航

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        var mode = navigationContext.Parameters.GetValue<string>("Mode");
        var filePath = navigationContext.Parameters.GetValue<string>("FilePath");

        if (mode == "Scenario")
        {
            if (!string.IsNullOrEmpty(filePath))
                _pendingFilePath = filePath; // 缓存起来，等 READY 时处理
            // ✅ 如果当前不是 Monaco，且 WebView 已就绪，主动导航过去
            if (_webView2Initialized && _currentMode != WebViewMode.Monaco)
                _ = LoadMonacoEditor(_cachedText);
            else
                _currentMode = WebViewMode.Monaco; // 还没初始化，Loaded 时会按模式决定
        }
        else
        {
            _isJsReady = false;
            if (_webView2Initialized && MonacoWebView2.CoreWebView2 != null
                && MonacoWebView2.Source?.ToString().Contains("monaco-app") == true)
            {
                _currentMode = WebViewMode.None;
                MonacoWebView2.CoreWebView2.Navigate("about:blank");
            }
        }
    }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;

    public void OnNavigatedFrom(NavigationContext navigationContext) { }

    public async void Dispose()
    {
        if (MonacoWebView2 == null) return;

        // CoreWebView2 可能尚未初始化；旧实现直接解引用会在 catch 前中断后续释放
        try
        {
            var core = MonacoWebView2.CoreWebView2;
            if (core != null)
            {
                core.WebMessageReceived -= OnWebMessageReceived;
                core.ContextMenuRequested -= CoreWebView2_ContextMenuRequested;
            }
        }
        catch { }

        try { MonacoWebView2.Dispose(); } catch { }
        try { await WebView2Service.DisposeControlAsync(MonacoWebView2); } catch { }

        _webView2Initialized = false;
        _isJsReady = false;
    }

    #endregion
}
