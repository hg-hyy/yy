using Core.Events;
using Core.Interfaces;
using Core.Models;
using Core.Reporting;
using Core.Services;
using Shared.Services;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace TestModule.ViewModels;

public class UserProfileViewModel : BindableBase, IDialogAware
{
    // 1. 弹窗标题
    public string Title => "用户配置 / 待测站点";

    public List<string> PresetProductUrls { get; } = new()
    {
        "https://scwg.fudao.cn/login",
        "https://iotp.fudao.cn/login"
    };

    private string _uRL;
    public string Url
    {
        get { return _uRL; }
        set
        {
            if (SetProperty(ref _uRL, value)) NotifyConfigState();
        }
    }

    private string _userName;
    public string UserName
    {
        get { return _userName; }
        set
        {
            if (SetProperty(ref _userName, value)) NotifyConfigState();
        }
    }

    private string _passWord;
    public string PassWord
    {
        get { return _passWord; }
        set
        {
            if (SetProperty(ref _passWord, value)) NotifyConfigState();
        }
    }

    private bool _isPasswordVisible=false;
    public bool IsPasswordVisible
    {
        get => _isPasswordVisible;
        set => SetProperty(ref _isPasswordVisible, value);
    }

    private string _email;
    public string Email
    {
        get { return _email; }
        set => SetProperty(ref _email, value);
    }

    public DelegateCommand TogglePasswordCommand { get; }

    public DelegateCommand CancelCommand { get; }
    public DelegateCommand SaveConfigCommand { get; set; }

    // ── ★ 待测站点适配配置（2026-10-29）────────────────────────────────
    //    上面的 URL/账号口令 + 这里的表单选择器/跳转方式，共同构成"待测站点配置"。
    private string _siteUserSelector = "input[placeholder='请输入登录名']";
    /// <summary>登录名输入框选择器。</summary>
    public string SiteUserSelector
    {
        get => _siteUserSelector;
        set => SetProperty(ref _siteUserSelector, value);
    }

    private string _sitePasswordSelector = "input[placeholder='请输入密码']";
    /// <summary>登录密码输入框选择器。</summary>
    public string SitePasswordSelector
    {
        get => _sitePasswordSelector;
        set => SetProperty(ref _sitePasswordSelector, value);
    }

    private string _siteLoginButtonSelector = "button:has-text('登录')";
    /// <summary>登录按钮选择器。</summary>
    public string SiteLoginButtonSelector
    {
        get => _siteLoginButtonSelector;
        set => SetProperty(ref _siteLoginButtonSelector, value);
    }

    /// <summary>菜单跳转方式（Auto/PostMessage/Click）。</summary>
    public IReadOnlyList<string> JumpModeOptions { get; } = new[] { "Auto", "PostMessage", "Click" };
    private string _siteJumpMode = "Auto";
    public string SiteJumpMode
    {
        get => _siteJumpMode;
        set => SetProperty(ref _siteJumpMode, value);
    }

    /// <summary>页面承载方式（Auto/Iframe/Top）。</summary>
    public IReadOnlyList<string> CarrierOptions { get; } = new[] { "Auto", "Iframe", "Top" };
    private string _siteCarrier = "Auto";
    public string SiteCarrier
    {
        get => _siteCarrier;
        set => SetProperty(ref _siteCarrier, value);
    }

    private string _siteMenuCacheKeyPattern = "_LOCAL_MENU_LIST$";
    /// <summary>菜单缓存键正则（前端把菜单写进 localStorage 的键）。</summary>
    public string SiteMenuCacheKeyPattern
    {
        get => _siteMenuCacheKeyPattern;
        set => SetProperty(ref _siteMenuCacheKeyPattern, value);
    }

    private string _siteMenuWaitSeconds = "60";
    /// <summary>菜单扫描等待秒数（要覆盖登录耗时）。</summary>
    public string SiteMenuWaitSeconds
    {
        get => _siteMenuWaitSeconds;
        set => SetProperty(ref _siteMenuWaitSeconds, value);
    }

    private string _siteJumpMessageName = "radp::jumpMenu";
    /// <summary>菜单跳转的 postMessage 名。</summary>
    public string SiteJumpMessageName
    {
        get => _siteJumpMessageName;
        set => SetProperty(ref _siteJumpMessageName, value);
    }

    // ── ★ 实机取证基线（2026-10-29）─────────────────────────────────────
    private string _evidenceStatus = "未采集";
    /// <summary>取证基线状态（版本/时间/页面数/指纹/是否过期）。</summary>
    public string EvidenceStatus
    {
        get => _evidenceStatus;
        set => SetProperty(ref _evidenceStatus, value);
    }

    private bool _isCollectingEvidence;
    /// <summary>正在采集取证基线。</summary>
    public bool IsCollectingEvidence
    {
        get => _isCollectingEvidence;
        set => SetProperty(ref _isCollectingEvidence, value);
    }

    private string _evidenceLog = "";
    /// <summary>采集日志（给用户看进度）。</summary>
    public string EvidenceLog
    {
        get => _evidenceLog;
        set => SetProperty(ref _evidenceLog, value);
    }

    private string _evidenceVersions = "";
    /// <summary>历史版本清单（v3 2026-10-29 15:02 · 42 页 · a1b2c3…）。</summary>
    public string EvidenceVersions
    {
        get => _evidenceVersions;
        set => SetProperty(ref _evidenceVersions, value);
    }

    public DelegateCommand CollectEvidenceCommand { get; }
    public DelegateCommand OpenEvidenceFolderCommand { get; }

    // ── ★ 必填校验 + 一键连通性检测（2026-11-18）──────────────────────────
    //   痛点：配置缺项时旧行为只是"提示 Please enter a valid URL"，
    //   口令留空甚至能保存成功，然后跑一轮 9 分钟才在登录处失败，
    //   报告写「导航失败」，根因（没配/填错）一个字都不提。
    private bool _isCheckingConnectivity;
    /// <summary>正在检测（按钮置灰 + 显示进度）。</summary>
    public bool IsCheckingConnectivity
    {
        get => _isCheckingConnectivity;
        set
        {
            if (SetProperty(ref _isCheckingConnectivity, value))
                NotifyProbeState();
        }
    }

    private bool _isCheckingDeep;
    /// <summary>正在深度检测（登录 → 扫菜单 → 试跳，通常 30~60 秒）。</summary>
    public bool IsCheckingDeep
    {
        get => _isCheckingDeep;
        set
        {
            if (SetProperty(ref _isCheckingDeep, value))
                NotifyProbeState();
        }
    }

    /// <summary>两个检测互斥：同时跑会抢同一个 CDP 页面，第二发必然报"连接被占用"。</summary>
    private void NotifyProbeState()
    {
        CheckConnectivityCommand?.RaiseCanExecuteChanged();
        CheckDeepCommand?.RaiseCanExecuteChanged();
    }

    private string _connectivityHeadline = "";
    /// <summary>一眼能看懂的结论（按钮旁边那行）。</summary>
    public string ConnectivityHeadline
    {
        get => _connectivityHeadline;
        set => SetProperty(ref _connectivityHeadline, value);
    }

    private string _connectivityDetail = "";
    /// <summary>逐步明细（TCP / HTTP / 登录页特征 / 登录验证）。</summary>
    public string ConnectivityDetail
    {
        get => _connectivityDetail;
        set => SetProperty(ref _connectivityDetail, value);
    }

    private string _connectivityColor = "#64748B";
    /// <summary>结论颜色：绿=通、黄=有提醒、红=不通。用字符串绑到 Foreground，避免再加转换器。</summary>
    public string ConnectivityColor
    {
        get => _connectivityColor;
        set => SetProperty(ref _connectivityColor, value);
    }

    public DelegateCommand CheckConnectivityCommand { get; }
    public DelegateCommand CheckDeepCommand { get; }

    /// <summary>保存前的必填校验结果（缺失项一次说全）。</summary>
    public IReadOnlyList<SiteConfigIssue> ConfigIssues
        => SiteConfigValidator.Validate(Url, UserName, PassWord);

    /// <summary>配置是否可执行（三样齐备且地址合法）。</summary>
    public bool IsConfigComplete => ConfigIssues.All(i => i.Level != SiteConfigIssueLevel.Error);

    /// <summary>界面上的实时提示：完整时为空串（不占视觉），缺项时逐条列出。</summary>
    public string ConfigHint
    {
        get
        {
            var missing = ConfigIssues.Where(i => i.Level == SiteConfigIssueLevel.Error).ToList();
            if (missing.Count == 0) return "";
            return "还没配全：" + string.Join("、", missing.Select(m => m.Field))
                   + " —— 缺项时跑用例会在第一步就失败";
        }
    }

    /// <summary>提示颜色：缺项红、正常绿（正常时不显示文字，颜色无所谓）。</summary>
    public string ConfigHintColor => IsConfigComplete ? "#10B981" : "#EF4444";

    /// <summary>三个必填项变化时刷新提示（校验是纯函数，直接重算即可）。</summary>
    private void NotifyConfigState()
    {
        RaisePropertyChanged(nameof(ConfigIssues));
        RaisePropertyChanged(nameof(IsConfigComplete));
        RaisePropertyChanged(nameof(ConfigHint));
        RaisePropertyChanged(nameof(ConfigHintColor));
    }

    private IStorageService _storageService;

    private IEventAggregator _ea;
    public UserProfileViewModel(IStorageService storageService,IEventAggregator ea)
    {
        CancelCommand = new DelegateCommand(OnCancel);
        SaveConfigCommand = new DelegateCommand(OnSaveConfig);

        TogglePasswordCommand = new DelegateCommand(() =>
        {
            IsPasswordVisible = !IsPasswordVisible;
        });

        CollectEvidenceCommand = new DelegateCommand(async () => await OnCollectEvidenceAsync());
        OpenEvidenceFolderCommand = new DelegateCommand(OnOpenEvidenceFolder);

        // 检测中禁用自己：重复点击会并发抢同一个 CDP 页面，第二发一定报"连接被占用"
        CheckConnectivityCommand = new DelegateCommand(
            async () => await OnCheckConnectivityAsync(),
            () => !IsCheckingConnectivity && !IsCheckingDeep);

        // 深度检测：再验"菜单能否扫出、样例能否跳过去" —— 这两件才是 quick_navigate 的依赖
        CheckDeepCommand = new DelegateCommand(
            async () => await OnCheckDeepAsync(),
            () => !IsCheckingConnectivity && !IsCheckingDeep);

        _ea= ea;
        _storageService = storageService;
        LoadAllData();
    }

    private void LoadAllData()
    {
        // 1. 加载配置
        var usermodel = _storageService.ConfigModel.UserConfig;

        Url = usermodel.Url;
        UserName = usermodel.Username;
        PassWord = usermodel.Password;
        Email = usermodel.Email;

        // 2. 站点适配配置
        var sp = usermodel.SiteProfile ?? new SiteProfile();
        SiteUserSelector = sp.UserSelector;
        SitePasswordSelector = sp.PasswordSelector;
        SiteLoginButtonSelector = sp.LoginButtonSelector;
        SiteJumpMode = sp.JumpMode.ToString();
        SiteCarrier = sp.Carrier.ToString();
        SiteMenuCacheKeyPattern = sp.MenuCacheKeyPattern;
        SiteMenuWaitSeconds = sp.MenuWaitSeconds.ToString();
        SiteJumpMessageName = sp.JumpMessageName;

        RefreshEvidenceStatus();
    }

    /// <summary>取证基线目录（工作区级，与用户配置同侧）。</summary>
    private string EvidenceDir
        => Path.Combine(_storageService.WorkspaceRoot ?? Path.GetTempPath(), "evidence");

    /// <summary>刷新基线状态与版本清单。</summary>
    private void RefreshEvidenceStatus()
    {
        var dir = EvidenceDir;
        var current = EvidenceBaselineStore.LoadCurrent(dir);

        if (current == null)
        {
            EvidenceStatus = "未采集 —— 生成用例时只能写结构性断言（不写具体中文文案）";
            EvidenceVersions = "";
            return;
        }

        var versions = EvidenceBaselineStore.ListVersions(dir);
        var latest = versions.FirstOrDefault();

        // 过期判定：当前版本不是最新版本，或采集时间超过 7 天
        bool stale = latest.version != 0 && current.Version < latest.version;
        bool tooOld = (DateTime.Now - current.CollectedAt).TotalDays > 7;

        EvidenceStatus =
            $"v{current.Version}　采集于 {current.CollectedAt:yyyy-MM-dd HH:mm}　页面 {current.Pages?.Count ?? 0} 个" +
            $"　指纹 {(string.IsNullOrEmpty(current.Hash) ? "-" : current.Hash)}" +
            (stale ? "　⚠ 已有更新版本（页面可能已变更）" : "") +
            (tooOld ? "　⚠ 采集已超过 7 天，建议重采" : "");

        EvidenceVersions = string.Join("\n", versions.Select(v =>
            $"v{v.version}　{v.at:yyyy-MM-dd HH:mm}　{v.pages} 页　{(string.IsNullOrEmpty(v.hash) ? "-" : v.hash)}"));
    }

    /// <summary>
    /// 采集实机取证基线：接入**产品自带浏览器**（功能测试页开的 WebView2），
    /// 登录目标站点后逐菜单取"可见文案 + 结构"，版本化保存。
    /// </summary>
    private async Task OnCollectEvidenceAsync()
    {
        if (IsCollectingEvidence) return;
        IsCollectingEvidence = true;
        EvidenceLog = "准备采集…";

        try
        {
            // 站点配置即时生效（采集也要用同一套选择器/跳转方式）
            ApplySiteProfileToRuntime();

            // 产品「功能测试」页开的 WebView2 默认 CDP 端口
            const int cdpPort = 9222;
            var cdp = $"http://127.0.0.1:{cdpPort}";

            var baseline = await Agent.Services.SutEvidenceCollector.CollectOverCdpAsync(
                cdp, Url, UserName, PassWord,
                msg => { EvidenceLog = msg; }, CancellationToken.None);

            var (path, version) = EvidenceBaselineStore.SaveVersioned(EvidenceDir, baseline);

            EvidenceLog = $"采集完成：v{version}（{baseline.Pages.Count} 个页面）";
            LogService.Instance.AddLog("UserProfileView",
                $"取证基线采集完成：v{version}，{baseline.Pages.Count} 个页面 → {path}", "success");

            RefreshEvidenceStatus();
        }
        catch (Exception ex)
        {
            EvidenceLog = "采集失败：" + ex.Message;
            LogService.Instance.AddLog("UserProfileView", $"取证基线采集失败: {ex.Message}", "error");
        }
        finally
        {
            IsCollectingEvidence = false;
        }
    }

    /// <summary>
    /// 一键连通性检测：先补必填校验，再探 TCP/HTTP/登录页特征，最后（浏览器在时）
    /// 真实提交一次登录验证账号口令。
    ///
    /// <para><b>顺序为什么不能颠倒</b>：地址没填/格式错时去发请求，只会得到
    /// 「请求超时」这类把配置问题伪装成环境问题的结论；有 Fail 时还去登录，
    /// 白等 20 秒。先拦配置、再探在线、最后验口令，每一步都只回答自己能确定的事。</para>
    /// </summary>
    private async Task OnCheckConnectivityAsync()
    {
        if (IsCheckingConnectivity || IsCheckingDeep) return;
        IsCheckingConnectivity = true;
        ConnectivityHeadline = "正在检测…";
        ConnectivityDetail = "";
        ConnectivityColor = "#64748B";

        try
        {
            // ① 配置完整性
            if (!TryValidateForProbe()) return;

            // ② 站点配置即时生效：检测用的选择器必须与跑批时是同一套
            ApplySiteProfileToRuntime();

            // ③ 站点层（TCP → HTTP → 登录页特征）
            var result = await SiteConnectivityProbe.ProbeAsync(Url);
            var steps = result.Steps.ToList();

            // ④ 登录层：站点不通就别再花 20 秒去登，先让用户修地址
            if (result.Ok)
            {
                ConnectivityHeadline = "正在验证账号口令…";
                var login = await Agent.Services.SiteLoginProbe.TryAsync(
                    Agent.Services.SiteLoginProbe.DefaultCdpPort, Url, UserName, PassWord,
                    msg => ConnectivityHeadline = msg);
                steps.Add(login);
            }

            var final = new SiteProbeResult(steps);
            ConnectivityHeadline = final.Headline;
            ConnectivityDetail = final.ToDisplayText();
            ConnectivityColor = !final.Ok ? "#EF4444" : final.HasWarning ? "#F59E0B" : "#10B981";

            LogService.Instance.AddLog("UserProfileView",
                $"连通性检测：{final.Headline}（{Url}）", final.Ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            ConnectivityHeadline = "✗ 检测过程异常：" + ex.Message;
            ConnectivityDetail = ex.ToString();
            ConnectivityColor = "#EF4444";
            LogService.Instance.AddLog("UserProfileView", $"连通性检测异常: {ex.Message}", "error");
        }
        finally
        {
            IsCheckingConnectivity = false;
        }
    }

    /// <summary>
    /// 深度检测：登录 → 扫菜单 → 试跳一个样例菜单。
    ///
    /// <para>与「检测连通性」的分工：那个回答"站点与账号对不对"（3~10 秒），
    /// 这个回答"执行链的前置条件成不成立"（30~60 秒）—— 菜单扫不出来或跳不过去，
    /// 55 条用例的第一步 <c>quick_navigate</c> 就会全部失败，而报告只会写
    /// "在导航地图中找不到菜单"，看不出是站点配置问题。</para>
    /// </summary>
    private async Task OnCheckDeepAsync()
    {
        if (IsCheckingConnectivity || IsCheckingDeep) return;
        IsCheckingDeep = true;
        ConnectivityHeadline = "正在深度检测（登录 → 扫菜单 → 试跳，约 30~60 秒）…";
        ConnectivityDetail = "这一步会真的登录并跳一个菜单，请等它跑完再操作浏览器。";
        ConnectivityColor = "#64748B";

        try
        {
            if (!TryValidateForProbe()) return;

            // 深度检测用的站点配置必须与跑批时一致（跳转方式/承载方式直接决定能不能跳过去）
            ApplySiteProfileToRuntime();

            var result = await Agent.Services.SiteDeepProbe.ProbeAsync(
                Agent.Services.SiteLoginProbe.DefaultCdpPort, Url, UserName, PassWord,
                msg => ConnectivityHeadline = msg);

            ConnectivityHeadline = result.Headline;
            ConnectivityDetail = result.ToDisplayText();
            ConnectivityColor = !result.Ok ? "#EF4444" : result.HasWarning ? "#F59E0B" : "#10B981";

            LogService.Instance.AddLog("UserProfileView",
                $"深度检测：{result.Headline}（{Url}）", result.Ok ? "success" : "error");
        }
        catch (Exception ex)
        {
            ConnectivityHeadline = "✗ 深度检测异常：" + ex.Message;
            ConnectivityDetail = ex.ToString();
            ConnectivityColor = "#EF4444";
            LogService.Instance.AddLog("UserProfileView", $"深度检测异常: {ex.Message}", "error");
        }
        finally
        {
            IsCheckingDeep = false;
        }
    }

    /// <summary>
    /// 检测前的配置校验（两个检测共用）。
    /// 返回 false 时已经把结论写进结果区，调用方直接 return。
    /// </summary>
    private bool TryValidateForProbe()
    {
        var issues = ConfigIssues;
        var errors = issues.Where(i => i.Level == SiteConfigIssueLevel.Error).ToList();
        if (errors.Count == 0) return true;

        ConnectivityHeadline = "✗ 配置不完整，先补齐再检测";
        ConnectivityDetail = SiteConfigValidator.Describe(issues);
        ConnectivityColor = "#EF4444";
        return false;
    }

    private void OnOpenEvidenceFolder()
    {
        try
        {
            Directory.CreateDirectory(EvidenceDir);
            Process.Start(new ProcessStartInfo("explorer.exe", EvidenceDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("UserProfileView", $"打开取证目录失败: {ex.Message}", "warning");
        }
    }

    // 2. 关闭请求事件（这是关键，由 Prism 自动挂载）
    public DialogCloseListener RequestClose { get; }

    // 3. 是否允许关闭
    public bool CanCloseDialog() => true;

    // 4. 弹窗打开时的逻辑
    public void OnDialogOpened(IDialogParameters parameters) { }

    // 5. 弹窗关闭后的逻辑
    public void OnDialogClosed() { }

    private void OnCancel()
    {
        RequestClose.Invoke(ButtonResult.Cancel);
    }

    /// <summary>把界面上的站点适配配置组装成 SiteProfile。</summary>
    private SiteProfile BuildSiteProfile()
    {
        var sp = _storageService.ConfigModel.UserConfig.SiteProfile ?? new SiteProfile();
        sp.LoginUrl = Url;
        sp.UserSelector = string.IsNullOrWhiteSpace(SiteUserSelector) ? sp.UserSelector : SiteUserSelector;
        sp.PasswordSelector = string.IsNullOrWhiteSpace(SitePasswordSelector) ? sp.PasswordSelector : SitePasswordSelector;
        sp.LoginButtonSelector = string.IsNullOrWhiteSpace(SiteLoginButtonSelector) ? sp.LoginButtonSelector : SiteLoginButtonSelector;
        sp.JumpMode = Enum.TryParse(SiteJumpMode, out MenuJumpMode jm) ? jm : MenuJumpMode.Auto;
        sp.Carrier = Enum.TryParse(SiteCarrier, out PageCarrierMode cm) ? cm : PageCarrierMode.Auto;
        sp.MenuCacheKeyPattern = string.IsNullOrWhiteSpace(SiteMenuCacheKeyPattern) ? sp.MenuCacheKeyPattern : SiteMenuCacheKeyPattern;
        sp.JumpMessageName = string.IsNullOrWhiteSpace(SiteJumpMessageName) ? sp.JumpMessageName : SiteJumpMessageName;
        if (int.TryParse(SiteMenuWaitSeconds, out int sec) && sec > 0) sp.MenuWaitSeconds = sec;
        return sp;
    }

    /// <summary>站点配置即时生效（保存前也生效，便于马上试跑）。</summary>
    private void ApplySiteProfileToRuntime() => SiteProfile.Current = BuildSiteProfile();

    // --- 业务逻辑 ---
    private void OnSaveConfig()
    {
        try
        {

            // ★★ 2026-11-18：必填校验改成「一次说全 + 指出后果」。
            //   旧行为只判 Url 空、提示还是英文（"Please enter a valid URL."），
            //   口令留空能保存成功 —— 然后跑一轮 9 分钟才在第一轮登录处失败。
            var issues = ConfigIssues;
            var errors = issues.Where(i => i.Level == SiteConfigIssueLevel.Error).ToList();
            if (errors.Count > 0)
            {
                MessageBox.Show(
                    SiteConfigValidator.Describe(issues)
                    + Environment.NewLine + Environment.NewLine
                    + "未保存。内置默认用例不含登录步骤，登录由框架统一完成，"
                    + "所以地址/账号/密码三项缺任一项，整批用例都会在第一步失败。",
                    "待测站点配置不完整",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 规范化地址（去空白、去尾斜杠）：用户常从浏览器地址栏连斜杠一起复制
            if (SiteConfigValidator.TryNormalizeUrl(Url, out var normalized, out _))
                Url = normalized;

            // ★ 执行策略开关不在本弹窗里编辑（默认关闭），保存时按原值带过去，
            //   否则 new UserConfig() 会把用户手工写进配置文件的开关悄悄清掉。
            var prev = _storageService.ConfigModel.UserConfig;

            var userModel = new UserConfig()
            {
                Url = Url,
                Username = UserName,
                Password = PassWord,
                Email = Email,
                SiteProfile = BuildSiteProfile(),     // ★ 站点适配配置与账号口令一起保存
                AllowAiSelfHealing = prev?.AllowAiSelfHealing ?? true,
                AiSelfHealAllTypes = prev?.AiSelfHealAllTypes ?? false,
                AllowAiOnlySteps = prev?.AllowAiOnlySteps ?? false,
                ConfigVersion = prev?.ConfigVersion ?? 1   // 已迁移过，别再回退成 0 触发迁移
            };
            _storageService.ConfigModel.UserConfig = userModel;

            // 执行策略即时生效（同一份配置，避免"改了要重启"）
            ExecutionPolicy.SelfHealScope = !userModel.AllowAiSelfHealing
                ? AiSelfHealScope.Off
                : userModel.AiSelfHealAllTypes ? AiSelfHealScope.All : AiSelfHealScope.LocatorOnly;
            ExecutionPolicy.AllowAiOnlySteps = userModel.AllowAiOnlySteps;

            _storageService.SaveAppConfig();

            // 站点配置运行时生效（登录/菜单扫描/快速导航都用它）
            ApplySiteProfileToRuntime();

            _ea.GetEvent<UserConfigChangedEvent>().Publish();

            LogService.Instance.AddLog("UserProfileView",
                $"用户配置保存成功: URL={Url}, Username={UserName}, 站点跳转={userModel.SiteProfile.JumpMode}, 承载={userModel.SiteProfile.Carrier}",
                "success");

            RequestClose.Invoke(ButtonResult.OK);

        }
        catch (Exception ex)
        {
            LogService.Instance.AddLog("UserProfileView", $"用户配置保存异常: {ex.Message}", "error");

        }
    }



}
