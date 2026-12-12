# 两个仓库的核心理念与可借鉴点（Hindsight / FreeHand）

> 2026-12-04。调研对象：`D:\github\hindsight`（hindsightai/hindsight，agent 记忆系统，LongMemEval SOTA，论文 arXiv:2512.12818）、`D:\github\FreeHand`（microsoft/FreeHand，极简 agent harness，论文 arXiv:2612.02442）。
>
> 结论先给：**这两个仓库恰好是 TestStudio Agent 的两个弱项各一面镜子** —— Hindsight 照的是「记忆怎么沉淀成信念」，FreeHand 照的是「提示词与上下文能有多克制」。

---

## 0. 一句话对照

| | Hindsight | FreeHand |
|---|---|---|
| 一句话 | 让 agent **学习**而不只是**记得** | 把**决策**全部交还给模型 |
| 反面靶子 | RAG 的"切片检索"、KG 的"手工建模" | 传统 harness 的 workflow / 工具分层 / plan mode |
| 核心机制 | retain → observations → mental models（三层沉淀） | 202 词提示词 + 一个 bash + **模型可编辑的 transcript.json** |
| 规模 | Postgres + pgvector，`consolidator.py` 4525 行，中文时间规则 1845 行 | 系统提示词 **202 词**，runtime 标准库 Python，无沙箱无审批 |
| 直接可用度 | **高**（我们的笔记/RAG 是它的退化版） | **中**（理念可搬，前提不可搬） |

---

## 1. Hindsight：核心理念

### 1.1 三层沉淀，而不是"一个大向量库"

README 的 Core Concepts 列了四样东西，但**它们不是同一层**（这点很容易读错）：

| 名称 | 是什么 | 存在哪 | 谁产生 |
|---|---|---|---|
| **World facts** | 关于世界的事实（"灶台是热的"） | `memory_units`（`fact_type='world'`） | retain 时 LLM 抽取 |
| **Experiences** | agent 自己的经历（"我摸了灶台，很疼"） | `memory_units`（`fact_type='experience'`） | retain 时 LLM 抽取 |
| **Observations** | **证据支撑的信念**，由多条记忆归纳而来 | `memory_units`（`fact_type='observation'`） | 后台 job 自下而上（`engine/consolidation/consolidator.py`） |
| **Mental models** | 对一个**常驻问题**的答案（"这个用户有什么偏好"） | **独立表** `mental_models` | 用户定义问题，后台重写 |

**所以 memory type 只有三类**（world / experience / observation），mental model 是另一层的东西，不是第四种 type。早期还有一个 `opinion` 类型（带 `confidence_score`），**已被删除** —— 这一点直接影响下面 §3.1 的建议。

关键区分（`consolidator.py:1-20` 的模块注释原文）：

> Observations are distinct from mental models (pinned reflections).
> - Observations: auto-generated bottom-up by this engine from raw facts
> - Mental models: user-defined queries stored in the `mental_models` table, refreshed on demand via reflect

**这是两条不同的路**：observation 是"归纳出来的"，mental model 是"被提问出来的"。前者没有预设问题，后者有。

### 1.2 Observations 的三个字段，是它区别于"笔记"的全部

`memory_units` 表里 `fact_type='observation'` 的行带（`consolidator.py:6-11`）：

- `proof_count` —— 支持它的记忆条数
- `source_memory_ids` —— 具体是哪几条 UUID
- 变更轨迹落在**独立的 `observation_history` 表**（不是同表一个 JSONB 列），**每条约 50 条上限**

配合 README 那句话（`README.md:350-354`）：

> Each observation keeps its supporting evidence with exact quotes and a proof count, and is *refined* rather than overwritten when new evidence arrives, so new information strengthens, weakens or extends an existing belief instead of silently replacing it.

**"refine 而非覆盖"** 是这条设计的灵魂：新证据不是"改写结论"，而是"加强/削弱/扩展一个已有信念"。所以它能回答"你为什么这么认为"，而不是只给一个结论。

### 1.3 Mental model：读是 DB read，零检索零 LLM

`README.md:356-362`：

> A **mental model** is a standing answer to a question about a bank. You define the question once; Hindsight writes the answer, stores it, and rewrites it in the background as the bank learns more. **Reading one is a database read — no retrieval, no LLM call** — so an agent can boot with a page of settled knowledge instead of rediscovering it every session.

表结构（`alembic/versions/h3c4d5e6f7g8_mental_models_v4.py:71-85`）：`id / bank_id / subtype / name / description / entity_id / observations(JSONB) / links / tags / last_updated`，另加 `version / max_tokens / last_refreshed_at / structured_content`。

注意 `observations` 是 **JSONB 引用列表**，不是一段文本 —— 所以"答案"本身可追溯到 observation，observation 再可追溯到原始记忆。**三层证据链是通的**。

刷新是**按 delta 做的**（`engine/mental_model_refresh.py`）：新记忆里与问题相关的那些，产出 `update / append / delete` 三种动作；`delete` 若是"合并"语义，证据会转移而不是消失。

### 1.4 Recall：四路并行 + RRF + cross-encoder

`README.md:326-336`：

> Recall performs 4 retrieval strategies in parallel: Semantic (vector) / Keyword (BM25) / Graph (entity/temporal/causal links) / Temporal (time range filtering)
> The individual results are merged, ordered by relevance using **reciprocal rank fusion and a cross-encoder reranking model**, then trimmed as needed to fit within the token limit.

三个细节值得单独记：

1. **按 token 截断，不是 top-k**：`DEFAULT_RECALL_MAX_TOKENS = 4096`（`config.py`）。这是硬上限 —— top-k 的致命问题是"5 条可能是 200 token 也可能是 20000 token"，预算根本不可控。
2. **预算用语义档位而不是裸数字**（`config.py:1270-1280`）：`RECALL_BUDGET_FIXED_{LOW,MID,HIGH}` / `ADAPTIVE_{LOW,MID,HIGH}`，再加 `MIN/MAX` 夹逼；默认 `mid`。档位先映射成**候选条数**（`low=100 / mid=300 / high=1000`，单源上限 200），再由 rerank 收到 token 预算内。
2. **策略加权也用档位**（`config.py:1287-1294` 注释原文）：
   > Valid levels: low | medium | high. **The level (not a raw number) is the knob because the boost is applied on two different score scales**

   `engine/search/recall_boost.py:82-84` 把档位映射成"实际效果"写清楚了：
   ```
   low=2.0    100 slots left to other arms; boosted arm protected to rank 200.
   medium=4.0  60 slots left;               protected to rank 240.
   high=8.0    33 slots left;               protected to rank 267.
   ```
   这是"设计取舍写在代码注释里"的典范 —— 它解释的不是"参数是多少"，而是"**这一档到底换来什么、牺牲什么**"。

### 1.5 Reflect 是 read-only —— 这条最容易误解

`reflect` **不做任何持久化**。它是一次"更贵的检索 + 推理"：给定问题，跨 observation / fact / mental model 做多轮搜索，返回一段分析。

**更新认知是另一条路**：`mental_model_refresh` 拿新记忆产出 `update / append / delete` 落到 `mental_models` 表。

所以三个操作的分工是干净的：

| 操作 | 读/写 | 做什么 |
|---|---|---|
| `retain` | 写 | 抽事实 + 实体 + 时间 → `memory_units` |
| `recall` | 读 | 4 路召回 → RRF → rerank → token 截断 |
| `reflect` | **只读** | 多轮搜索 + 推理，不改任何东西 |

这个区分很重要：把 reflect 当成"会自我更新的记忆"是错的。真正的"学习"发生在 consolidation（归纳 observation）与 mental model refresh（重写常驻答案）这两条后台链路里。

### 1.6 中文时间：1845 行规则，不是"交给 dateparser"

`engine/chinese_temporal_periods.py` 1845 行，模块注释：

> Chinese period expressions need a dedicated rule set because dateparser frequently returns None, single-day windows for whole periods, or substring false positives for Chinese queries.

它甚至做了简繁归一（`_CHINESE_TEMPORAL_TRANSLATION` 把 `週/禮/個/兩` 映射到简体）。**"上周三"、"上个月"、"去年Q3" 这类查询在中文场景下是刚需**，靠通用库必然错。

### 1.7 其它几条值得记的

- **Decision models**（`engine/decision_model.py` 920 行）：0.8B 小模型回答"这条事实是新的吗""这几条记忆哪个相关""这会不会改变某个 page"，**返回 typed answer 而不是文本**。目的是"少调用大 LLM"。
- **Memory Defense**：每个 bank 可开，45 个 pattern 扫 secret/PII，命中即 `[REDACTED:github_token]` 或整条拒收。
- **实体解析不用 LLM**：spaCy + trigram 相似度 + 共现统计。只有"抽事实"这一步用 LLM，**规范化（合并同义实体）是纯算法** —— 因为这一步量大、可判定，用 LLM 既慢又不稳定。
- **"嵌入模式"仍要 Postgres**：`hindsight-embed` 起的是本地 Postgres（`pg0`），不是 SQLite。所以它没有"轻量单文件"的形态 —— 这一点不要误读成"可以照搬到桌面产品"。

---

## 2. FreeHand：核心理念

### 2.1 系统提示词全文 202 词，逐字抄录

`src/freehand/prompt.md`（全文就这四段）：

```
You are a coding agent. You run inside a minimal framework: one loop that sends this
conversation to you, executes the tools you call, and appends their results. Nothing else
is decided for you. How you approach the task, how you use your context, and so on are all
yours to manage. We do not restrict how you complete the task; your goal is to complete it
as efficiently and accurately as possible, giving it your best effort.

Tool: bash.

Your editable context is stored in {transcript_path}. The framework writes it after every
turn. You can edit it to remove, shorten or reorganize anything; if the file changes, your
version is what gets sent next. Good context management should reduce overhead and remove
irrelevant information from the context so you can stay more focused and do better work.
To view an image, add it as {image_part} to {transcript_path}; you will see it on the next turn.

After each turn the framework appends one line with the turn number, the current context
size, tokens and cost so far, and elapsed time. When the task is done, reply without calling
a tool: that reply ends the task, so say what was produced and where.
```

**它刻意不包含**：没有 workflow 步骤、没有"你必须先读文件"、没有"不要猜测"、没有工具选择表、没有输出格式、没有禁止事项清单。

### 2.2 上下文是一个**模型可编辑的文件**

这是全仓最核心的设计，也是与传统 harness 最根本的分歧。

`docs/usage.md:369-376`（默认行为）：

> By default, **the model decides what to keep by editing its own transcript**. To enable automatic rolling summaries... turn on Summarize automatically...

`src/freehand/runtime/agent.py:4-17` 的会话目录说明：

> `transcript.json` the input items sent to the model, **rewritten after every turn; an edited file replaces the in-memory transcript before the next call (reverted, with the error shown, if the API rejects it)**
> `.state/` — `meta.json`（counters, hashes）, `transcript.last_good.json`, `last_error.txt`

三个要点：
1. 模型改文件 → 下一轮就发它改后的版本（`transcript_edits` 是被计数的指标）
2. **API 拒绝就回滚**（`transcript.last_good.json` 是安全网）—— 所以不是"放任模型乱删"，而是"编辑要过 API 校验"
3. 删掉的东西**真的不进上下文**，不是"标记为已压缩"

### 2.3 工具输出上限 40000 字符 —— 比传统 harness 大 5 倍

`src/freehand/runtime/agent.py:212` 默认 `tool_output_max_chars: 40000`。

对比 TestStudio 的 `ToolResultPruner`（`InlineLimit = 8000`，头尾各 `1500` —— `Middlewares/ToolResultPruner.cs:30-36`）。FreeHand 是 40000，正好 5 倍。它敢放大，前提是**上下文由模型自己裁**：在工具层激进裁剪，等于在模型还没看到之前就替它做了判断。

### 2.4 其它

- **Skills 只发 name + description + path**（`docs/usage.md:127-134`）："nothing of a skill is in the context until then"，模型自己读文件。
- **每轮追加一行状态**（prompt.md 第三段）：turn / context size / tokens / cost / elapsed —— 让模型**自己看得见成本**。
- **Steering**：GPT-6 走 Responses API 的 WebSocket `response.steer`，把用户消息注入**正在写的那一轮**（`docs/usage.md:358-367`）。
- **彻底没有**：subagent（`grep subagent` 在 `src/freehand/` 零命中）、plan mode（零命中）、沙箱、审批。

### 2.5 它自己的边界写得很清楚

`docs/security.md:1-12`：

> Freehand is a local tool that acts with your permissions. It has **no sandbox and no approval prompt**: you draw the boundary around Freehand, and inside it every decision is the model's.
> **Repository content is untrusted input.** ... a hostile file or web page can try to steer it (prompt injection); without a sandbox, a steered model can do anything a command can.

README 也明说：**弱模型上传统 harness 更好**（"with weaker models, traditional harnesses still do better"）。

---

## 3. 对 TestStudio 的可借鉴点

先摆现状（这些是我在仓里核过的，不是猜）：

| 能力 | TestStudio 现在 | 差距 |
|---|---|---|
| 笔记 | `ContextNote` 只有 `id/title/at/chars/messages/head/file`（`Core/Context/ContextNoteStore.cs:9-18`） | 无证据、无置信度、无变更史 |
| 检索 | `_docCollection.SearchAsync(query, recall, ...)` —— **只有向量一路**（`Agent/Services/AgentFactory.cs:2210`） | 无 BM25、无时间过滤、无融合 |
| 工作记忆 | 每会话一个 `memory.md`，**每轮全量注入**（`Core/Services/WorkingMemoryService.cs:22`） | 无"常驻答案"形态，注入即付费 |
| 提示词 | 产品 SOP（数十 KB，随模式变）+ `AgentDisciplinePolicy`（约 2000 字符，**每轮必发**） | 行为纪律部分偏重 |
| 工具 | 156 个 + 意图路由 + 单调挂载 | 与 FreeHand 的"一个 bash"完全相反（这是产品需要，不是债） |
| 审批 | 三态（Regular/Explicit/Prohibited）+ 目录信任 + 规则表 | FreeHand 完全没有，**不能搬** |

### 3.1 直接可搬（成本低、收益确定）

**① 笔记加 `evidence` 与 `proof`（Hindsight 的 observation 三字段）**

现在 `ContextNote` 是一次性的快照（`head` + 字符数，`Core/Context/ContextNoteStore.cs:9-18`）。改成：

```csharp
public List<string> Evidence { get; set; }   // 哪几次会话 / 哪条工具输出支撑它
public int ProofCount { get; set; }          // 被独立确认过几次
public List<string>? History { get; set; }   // 之前几版的结论（refine 而非覆盖），带上限
```

收益：模型问"为什么你认为这个用例会超时"时，能给出证据而不是复述结论。

**但不要加"置信度"** —— Hindsight 自己把带 `confidence_score` 的 `opinion` 类型删掉了。让 LLM 打一个 0~1 的分数，既不可校准也不可比，最后没人看。**可数的证据比自评的分数可信。**

**冲突处理要一起抄**（这条比字段更重要）：新事实与旧 observation 的关系只有四种 ——
`unrelated / repeats / changes / ends`，且**按 `mentioned_at` 判新旧，不按处理顺序**
（后台任务的调度顺序会被打乱，时间戳不会）。删除也分三型：`refuted`（被否定）/
`superseded`（被取代）/ `merged_into`（合并），**后两者的证据要转移而不是消失**。

现在的 `ContextNote` 是 append-only：同一件事记了两遍（一次"超时"、一次"不超时"），
就是两条并存的文本，模型只能自己猜哪条新。加上 `changes / ends` 与 `mentioned_at` 之后，
"最新那条"是算出来的，不是猜出来的。

成本：`ContextNoteStore` 加三个字段 + 写入时填来源。**这是本次调研里性价比最高的一条。**

**② 把已有的 FTS5+BM25 接到 RAG 上（不是新建能力）**

先纠正一个容易搞错的前提：**TestStudio 已经有 FTS5 + BM25 了** —— `SosTools` 的正文搜索就是 `FTS5 MATCH + bm25 排序`（`Core/Interfaces/ISosDbService.cs:32-49`，`Core/Models/SosTextModels.cs:59` 明确写着"bm25 分值（越小越相关，FTS5 的约定）"）。

缺的是**它只服务 SOS 正文，没接到 RAG 文档检索**：`_docCollection.SearchAsync(query, recall, ...)` 只有向量一路（`Agent/Services/AgentFactory.cs:2210`）。

所以这条不是"加能力"，是"把已有能力接到缺它的地方"：RAG 检索加一路 BM25，与向量结果做 RRF 融合（Hindsight 的 `engine/search/fusion.py:49-105`，公式 `score(d) = Σ 1/(k + rank(d))`，`k=60`）。

为什么值得：向量对**精确标识符**（用例 ID、错误码 `CS0246`、文件路径）天然弱，而这正是测试场景里最高频的查询形态。

一个必须带上的前提：代码里已有"SQLite 没编 FTS5 就降级为按文件名搜"的分支（`SosTools.cs:33`），RAG 复用同一条路时要同样降级 —— 否则在没编 FTS5 的构建上会从"只有向量"变成"检索直接报错"。

**③ RAG 检索按 token 截断，而不是 top-k**

现在是 `recall` **条数**（`AgentFactory.cs:2258` 的 `RerankTopK` / `RerankCandidates`）。问题是**条数不等于预算**：命中的 5 条可能 200 token，也可能 20000。

改成 Hindsight 的口径：候选仍按条数召回，但**注入前按 token 硬上限截断**（`DEFAULT_RECALL_MAX_TOKENS = 4096` 是它的默认值；我们对齐历史预算的份额，比如 3000）。

为什么值得：现在 `ContextBudgetMeter` 的 `tokBudget` 是"历史 + RAG + SOP"三者竞争的，而**其中 RAG 那一项不可控** —— 它的 token 量取决于命中文档的长度，不由预算决定。改成 token 截断后，这个数才真的可预算。

**④ 每轮给模型回灌一行成本**

FreeHand 的 prompt.md 第三段：turn / context size / tokens / cost / elapsed。TestStudio 的 `TokenMeter` 已经有全部数据，只是**只给 UI 看，不给模型看**。

收益：模型自己会在"再搜一次"和"直接答"之间做成本权衡 —— 这是最便宜的自我约束手段。

### 3.2 需改造（有前提）

**⑤ Mental model：把"常驻问题"做成 DB read**

现在 `memory.md` 每轮全量注入。改成 Hindsight 的形态：

- 定义几个常驻问题：「这个产品的常见故障模式」「这个用户的偏好」「这个工作区的测试约定」
- 后台（turn 结束后，与 `PrimeCompaction` 同一时机）重写答案
- 注入时**只注入答案，不注入推理过程**

前提：需要先有 ①（evidence），否则"后台重写的答案"无法追溯，改错了没人发现。

**⑥ 中文时间解析**

`chinese_temporal_periods.py` 1845 行是重资产，但**不需要抄全部**。TestStudio 的场景窄得多（日志时间、用例时间、"上周的失败用例"），可以先做 20~30 个高频模式（今天/昨天/上周/上个月/最近N天/去年Q3），覆盖 90% 场景。

**⑦ 提示词分层：行为纪律瘦身**

FreeHand 202 词的前提是"前沿模型 + 单用户 CLI"。TestStudio 的 SOP 是**产品知识**（几十 KB，且按问题检索命中段落），不能砍；但 `AgentDisciplinePolicy`（约 2000 字符，**每轮必发**）是**行为规则**，正是 FreeHand 证明"可以极简"的那一类。

建议：把纪律拆成"红线（必发，~300 字）+ 其余（按需注入）"。判据现成 —— P2-15 的 `PromptCacheMeter` 已经在记 `inst=<字符数>`，改完直接看数字。

### 3.3 不能搬（前提不成立）

| 做法 | 为什么不能搬 |
|---|---|
| **无沙箱、无审批** | TestStudio 是企业桌面产品，`Explicit` 档（不可逆）与三态审批是核心资产。FreeHand 敢不要，是因为它是"你自己电脑上的 CLI，边界由你画" |
| **单一 bash 工具** | 156 个工具是**产品能力**（跑用例/部署/查知识库），不是脚手架。FreeHand 的模型可以 `cat` 任何文件，我们的模型不能"用 bash 跑一条测试用例"——那需要引擎、报告、截图 |
| **模型自由编辑 transcript** | 可搬的只有"编辑 + API 校验 + 回滚"这套骨架。但 TestStudio 是多会话 Web + 桌面双宿主，`transcript.json` 落盘后**谁都能改**，需要 per-session 隔离 + 审计。建议先只对"桌面单用户"开 |
| **不做 subagent** | 我们的子 Agent 是"文档侧读 PRD / 执行侧动环境"的职责隔离，不是任务分解的优化 |

---

## 4. 优先级建议

| 序 | 事项 | 成本 | 为什么排这个位置 |
|---|---|---|---|
| 1 | 笔记加 `evidence/proof/history` | 小 | 一切"记忆沉淀"的地基；没有它，后面的 mental model 无法追溯 |
| 2 | 检索加 BM25 + RRF（复用 SOS 那套 FTS5） | 小 | 测试场景的查询里，精确标识符占比极高，向量单独一路是明显短板 |
| 3 | RAG 注入改按 token 截断 | 小 | 让 `tokBudget` 真的可预算；现在 RAG 那一项不可控 |
| 4 | 每轮回灌成本行 | 极小 | 改 3 行，立刻让模型有成本感 |
| 5 | 纪律提示词瘦身 | 中 | 有 `PromptCacheMeter` 做判据，可量化 |
| 6 | Mental model 化 `memory.md` | 大 | 依赖 ①；且要先想清"哪些问题是常驻的" |
| 7 | 中文时间解析 | 中 | 独立，可增量做 |

**不建议**现在碰"模型可编辑 transcript"：收益集中在超长会话，而我们的会话已经被 `TrimToBudget` + 轮换 + 压缩三层管住；引入一个"模型能改上下文"的通道，等于在审计链上开一个口子，得先想清怎么记"它删了什么"。

---

## 5. 一句话总结

**Hindsight 教的是「记忆要能追溯」** —— 三个字段（proof / evidence / history）比任何花哨的检索算法都重要。
**FreeHand 教的是「约束要能自证」** —— 它把 202 词之外的每一条规则都当成"待证明的必要性"，而我们的 SOP 里有一半是"当年怕它犯错"加上的。

两条都不需要照抄实现，需要照抄的是**它们对自己每一个设计的追问方式**。
