# 默认模板（随产品发行的模板库）

放置「内容模板」。产品在**启动选项目 / 切换工作区 / 新建项目**时，由
`StorageService.SeedDefaultTemplates()` 自动播种到 `<工作区>/Templates/<类别>/`，
不需要再手工拷文件。

## 目录名 = 物理文件夹名 = `FolderCategory` 枚举名（一一对应）

| 目录 | 内容 |
|---|---|
| `TestCaseTemplates/` | 测试用例模板（xlsx，导入用例用） |
| `WordTemplates/` | Word 导出套版（`plan.docx` / `report.docx`） |

> **方案 / 报告模板已下线**（2026-11-04）：四类（功能/稳定性/性能/安全）的章节结构
> 全部写在 `src/Agent/Resources/Prompts/generation.md` 的对应 `# [TASK_*]` 段里，
> 生成时不再读模板、也不再让你选模板。理由：模板内容每次都要塞进 prompt（费 token），
> 而且多一次"必须先选模板"的交互，收益只剩个位数的格式参考。

## 不要放这里

- `SkillTemplates/` → 放 `src/Agent/Templates/DefaultSkills`（发行库**直接生效**）
- `AgentTemplates/` → 放 `src/Agent/Templates/DefaultAgents`（同上）

技能与子 Agent 走的是「只读发行库 + 工作区可选 overlay」：把它们的副本播种进工作区，
只会多出一份会压住内置新版的文件（`SkillLibrary.ClassifyOverlay` 的旧镜像坑）。
播种代码已显式排除这两类，遇到会写一条 warning 日志。

## 播种规则

- **只补缺失**：目标工作区已有同名文件 → 跳过，绝不覆盖用户改过的模板。
- 支持子目录，按相对路径复制。
