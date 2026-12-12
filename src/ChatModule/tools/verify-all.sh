#!/usr/bin/env bash
# ─────────────────────────────────────────────────────────────────────────────
# ChatModule / Agent 侧契约总入口（2026-11-15）
#
# 为什么单独一份：电气那份 verify-all.sh 只管 WebView2 画布契约，
# 这些 harness 一直各自 dotnet run，没人统一跑 —— 套件不在总入口里 = 没写。
#
# 默认跑「离线门禁集」：不依赖外网、向量模型、WPF 真机窗口，且当前能稳定返回 0。
#   verify-tool-approval 2026-11-15 已修复（补 StubDialogService.ShowAskUser +
#   新增 user-questions 分节），68/0 稳定通过，纳入默认门禁。
#   verify-ui-perf 是同日 P0 的 UI 性能契约（流式渲染 / 日志线程 / 截断 / 序列化）。
#   verify-chat-image / verify-paste-image 同日离线化：前者自建 STA Application，
#   无真机截图时自造探针图；后者用内存 DataObject，都不需要真机窗口。
#   verify-mode-switch 是同日「切模式会凭空新建会话」报障的回归（切模式只换
#   SOP/工具集，必须保留 CurrentSessionId 并走 RestoreSessionAsync 恢复）。
#   verify-tool-gap 是同日第二段报障的回归（老配置槽位盖住模式默认工具集 /
#   非 Excel 用例文件导入器返回 null 导致 NRE / 缺工具必须先 AskUser）。
#   verify-context-status 是同日第三段报障的回归：生成链工具挂上后，模型按 SOP
#   调 GetCurrentContextStatus，SelectionContext.ScenarioModel 默认 null ⇒ NRE。
#   钉住「AI 工具遇空/坏上下文必须返回可解析 JSON，不许抛回生成链」。
#   verify-tool-routing-coverage 是同日「测试模式工具太多」的回归：32 个内置工具
#   没进 ToolRoutingCatalog.Groups ⇒ 走「不认识一律常挂」兜底，每轮全量发 schema。
#   钉住装配清单 0 漏收录、新组有触发词、MaxMounted 真的约束 Select。
#   verify-agent-discipline 是 2026-11-16 判据层落地：红线与副作用 / 数据非指令 /
#   记忆护栏 / 长任务四段纪律的措辞、注入位置、与 ToolAccessPolicy 的口径一致性、
#   以及注入长度预算（Instructions 每轮付费，沉默膨胀同样要拦）。
#   verify-bg-jobs 是 2026-11-16 后台任务链路：rg 搜索 → 脱离本轮 → 落盘 →
#   投收件箱 → 叫醒 agent → 出声。链上每一环都是静默失效（不会报错，只表现为
#   「它说在跑，然后什么都没有」），所以逐环钉死：Task.Run 不传令牌、先投递后 ack、
#   通知与插话分队列、失败不叫醒、重启标 Interrupted、音效可关。
#   verify-agent-budget 是 2026-11-17 预算与兜底三件：分段 token 估算 + 自校准、
#   输出上限按剩余窗口联动、卡住检测（合取判据、只提示不拦）、SOP 段落三级兜底。
#   这四个都是「不报错、只是结果不对」：钱多花、输出莫名截断、正常重试被掐死、
#   换个说法就整段 SOP 不注入。所以逐条钉住判据形状（不是钉实现细节）。
#   verify-agent-eval 是 2026-11-18 审计阶段二第 4 条的评测基线：用例集（eval/cases/*.json）
#   要有断言、mustCall 的工具名必须真实注册、3 次重复的汇总算术、基线的"回归不覆盖"判据、
#   以及从真实会话日志回算事实（NoFinalAnswer 不算成功）。执行体在这里是剧本化的假轨迹
#   —— 门禁不联网，真模型评测走 live 执行器（离线跑不了，不能进默认集）。
#   verify-tool-errors 是 2026-11-18 审计 P1-1 的结构化错误：Fatal / Denied 必须是独立 Code
#   （混进 UpstreamBroken ⇒ 整轮中断被当成"换个方式再试"），文本失败要有码（本仓约 70 处
#   `return "错误：…"` 不抛异常），且失败文本判定只能有一个出处。
#   verify-task-state 是 2026-11-18 审计 P1-2 的长任务状态账：第三态 Interrupted、原子写、
#   重启恢复幂等（任务与步骤一起归一）、四套表登记。缺任何一条都表现为"任务凭空消失/卡在半路"。
#   verify-sandbox-boundary 是 2026-11-18 审计阶段三第 7 条的结论固化：本仓**不做** OS 级沙箱，
#   RunPythonSandbox 是"审批边界 + 运行环境隔离"，措辞必须与能力一致；环境变量白名单里不许有凭据；
#   两个试验件（受限令牌 / AppContainer）保持"负结果存档"身份，主链不许引用它们。
#   verify-otlp-trace 是 2026-11-18 审计阶段三第 8 条的观测出口：默认关、关掉零开销、
#   一轮 = 一条 trace、工具 span 挂 parent、属性只带指纹不带正文、导出失败不影响调用方。
#   不带网络：SendOverride 全程替代（否则门禁就成了"collector 起没起"的随机测试）。
#   verify-context-notes 是 2026-11-18 审计阶段三第 9 条的窗口轮换：被裁掉的旧段落要真存下来、
#   桩里给出的工具必须真的注册、切点不许被轮换改动（保留集逐条一致）、同一段内容重复归档幂等。
#   verify-credential-hygiene 是 2026-11-18 凭据卫生 P0：默认值不许再带真实口令、
#   老配置只清"仍是旧默认值"的那几项（用户填过的不动、幂等、清完落盘）、
#   工具输出与脱敏器不泄露口令。harness 的假值必须显式标注 `gate-ok: fake-credential`。
#   verify-plan-approval 是 2026-11-18 无人值守 L2 第 1 项：方案审核端口不许无限等待
#   （旧实现裸 await 模态窗口 ⇒ 人不在场时整链停住且不报错），超时放行必须标来源与方案头标记，
#   block 模式超时不许偷偷放行。P5 直接跑"弹窗永不返回"的验收判据。
#   verify-ask-user 是 2026-11-18 无人值守 L2 第 2 项：提问工具必须异步且走 AskUserPolicy
#   （同步 + 模态 = 工具线程被钉住，需求澄清问一句就停一整晚），四种"没答案"必须给四种说法，
#   auto 模式真的不弹窗。B3 直接跑"弹窗永不返回"的验收判据。
#   verify-app-sop 是 2026-11-18 应用级 AGENTS.md / SOP：两份文件必须被拷进**产品**输出目录
#   （少拷一次 = 提示词整段失效，现象只是"agent 不听话"），SOP 每段都要带 keywords，
#   典型请求必须命中正确段、闲聊必须零命中，预算内不截半段。
#   verify-unattended-exec 是 2026-11-18 无人值守 L2 第 3 项：单条也要能判红继续、
#   off 优先于调用方请求、"仍在运行"必须带进度且不许说成失败、等待上限可调。
#   verify-report-input 是 2026-11-18 无人值守 L2 第 4 项（上）：报告不再只认 UI 选择集，
#   runIds > 选中 > latest 的优先级、方案跟随执行结果引用、没数据时给三条出路。
#   verify-defect-drafts 是 2026-11-18 无人值守 L2 第 4 项（下）：失败用例自动建缺陷**草稿**。
#   环境/缺预期不建单、Id 确定性幂等、执行期与报告期共用同一判据、报告里草稿单列且不进遗留统计。
#   --all 追加以下不进默认门禁的套件（各自有明确原因，不是遗漏）：#     · verify-session-truth  → 需要真机会话数据，得用 --product 指向产品目录
#     · verify-sandbox        → Tier-2 AppContainer 的**负结果存档**，本来就会报 FAIL，
#                               结论是「不要接入主链路」，不能当门禁
#     · 其余 UI / 图像 / RAG 项 → 需要真机窗口或外部模型
# 跑法：bash src/ChatModule/tools/verify-all.sh [--all]
# ─────────────────────────────────────────────────────────────────────────────
set -u

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../../.." && pwd)"

# ★★★ 2026-12-02：门禁跑批的临时文件一律收到仓库内，跑完清掉。
#   两处来源：① 每个 harness 都是 `dotnet run`（会编译，MSBuild 往 %TEMP%\MSBuildTemp* 写）；
#   ② harness 自己用 Path.GetTempPath() 建夹具（ts-*）。
#   实测系统临时目录里攒了 126 个 ts-* 与 8 个 MSBuildTemp*（构建被强杀时不会自清）。
#   .gitignore 已忽略 .build-tmp-verify/。
BUILD_TMP="$ROOT/.build-tmp-verify"
rm -rf "$BUILD_TMP" 2>/dev/null
mkdir -p "$BUILD_TMP"
# ★ 必须传 **Windows 路径**：dotnet 是原生进程，不认 /c/Users/... 这种 POSIX 写法，
#   认不出来时会静默回落到系统临时目录（等于这条重定向没生效）。
if command -v cygpath >/dev/null 2>&1; then
  export TEMP="$(cygpath -w "$BUILD_TMP")" TMP="$(cygpath -w "$BUILD_TMP")"
else
  export TEMP="$BUILD_TMP" TMP="$BUILD_TMP"
fi
trap 'rm -rf "$BUILD_TMP" 2>/dev/null || true' EXIT

CORE=(
  verify-a2a
  verify-subagent
  verify-working-memory
  verify-tool-approval
  verify-ui-perf
  verify-chat-image
  verify-paste-image
  verify-mode-switch
  verify-tool-gap
  verify-context-status
  verify-tool-routing-coverage
  verify-agent-discipline
  verify-bg-jobs
  verify-agent-budget
  verify-perf-vitals
  verify-engine-contract
  verify-idempotency
  verify-agent-eval
  verify-tool-errors
  verify-task-state
  verify-sandbox-boundary
  verify-otlp-trace
  verify-context-notes
  verify-credential-hygiene
  verify-plan-approval
  verify-ask-user
  verify-app-sop
  verify-unattended-exec
  verify-report-input
  verify-defect-drafts
)

EXTRA=(
  verify-session-truth
  verify-sandbox
  verify-dialog-ui
  verify-editor-open
  verify-local-exec
  verify-multimodal
  verify-rag-retrieval
)

LIST=("${CORE[@]}")
if [[ "${1:-}" == "--all" ]]; then
  LIST+=("${EXTRA[@]}")
  echo "模式：全部套件（含需要真机 / UI / 外部模型的项）"
else
  echo "模式：离线门禁集（--all 追加需真机 / UI / 负结果存档的套件）"
fi

pass=0
fail=0
skipped=0

for name in "${LIST[@]}"; do
  proj="$HERE/$name/$name.csproj"
  if [[ ! -f "$proj" ]]; then
    echo "  ~ $name（无 csproj，跳过）"
    skipped=$((skipped + 1))
    continue
  fi

  output="$(cd "$ROOT" && dotnet run --project "src/ChatModule/tools/$name/$name.csproj" -v:quiet 2>&1)"
  code=$?
  summary="$(printf '%s\n' "$output" | grep -E '^[0-9]+/[0-9]+|TEST EXECUTION SUMMARY|汇总:.*PASS.*FAIL|存在失败|全绿' | tail -2 | tr '\n' ' ')"
  [[ -n "$summary" ]] || summary="exit $code"

  if [[ $code -eq 0 ]]; then
    echo "  + $name  ${summary}"
    pass=$((pass + 1))
  else
    echo "  ! $name  ${summary}"
    printf '%s\n' "$output" | tail -25 | sed 's/^/      /'
    fail=$((fail + 1))
  fi
done

echo "────────────────────────────────────────"
echo "套件：通过 $pass / 失败 $fail / 跳过 $skipped"
[[ $fail -eq 0 ]] || exit 1
exit 0
