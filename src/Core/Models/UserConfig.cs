namespace Core.Models
{
    public class UserConfig
    {
        public string Url { get; set; } = "https://scwg.fudao.cn/login";
        public string Username { get; set; } = "administrator";
        // ★ 2026-11-18(凭据卫生 P0):旧默认值已清;空 = 未填写,由用户自己填.
        public string Password { get; set; } = string.Empty;
        public string Email { get; set; } = "admin@test.com";

        /// <summary>
        /// ★ 待测站点适配配置(2026-10-29):登录表单选择器,菜单跳转方式,页面承载方式,
        ///   菜单缓存键正则,菜单扫描等待秒数.与上面的 URL/账号口令同属"待测站点配置",
        ///   在用户配置弹窗里一起编辑保存 —— 接新系统不用改产品代码.
        /// </summary>
        public SiteProfile SiteProfile { get; set; } = new SiteProfile();

        /// <summary>
        /// ★ 是否允许 AI 自愈(2026-10-29 二次定版,默认 **true**,但只作用于"定位类失败").
        ///
        /// 历史:先默认 true(任何失败都修 3 轮 → 跑批不流畅,假绿),后一度改成默认 false
        /// (定位器漂移也直接停下转人工 → 用户实测"自愈怎么没了").现在默认开着,
        /// 但**只在失败性质是"元素未找到/超时/帧不对"时才修**,且每步 1 次,每用例 2 次预算.
        /// 断言失败/业务不符永不自愈.
        /// 由 <see cref="ExecutionPolicy"/> 在加载配置后同步(见 StorageService.LoadAppConfig).
        /// </summary>
        public bool AllowAiSelfHealing { get; set; } = true;

        /// <summary>
        /// ★ 自愈是否放宽到"任何失败"(默认 false = 仅定位类).
        /// 打开等于回到旧行为:会掩盖真实业务缺陷(假绿),除排障外不建议.
        /// </summary>
        public bool AiSelfHealAllTypes { get; set; } = false;

        /// <summary>
        /// 配置结构版本(★ 用于一次性迁移).0 = 2026-10-29 之前的旧配置.
        /// v1:AllowAiSelfHealing 语义从"全开/全关"改为"仅定位类",迁移时显式打开.
        /// </summary>
        public int ConfigVersion { get; set; } = 0;

        /// <summary>
        /// ★ 是否允许把"没有工具指令"的步骤交给 AI 现场执行(默认 false).
        /// 这类步骤本该被生成闸门拦掉,开着它等于"用 token 掩盖用例缺陷".
        /// </summary>
        public bool AllowAiOnlySteps { get; set; } = false;
    }
}
