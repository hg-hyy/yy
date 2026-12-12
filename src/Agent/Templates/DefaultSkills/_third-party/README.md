# 第三方技能来源

以下技能来自开源仓库 **addyosmani/agent-skills**（MIT License，许可证全文见同目录
`addyosmani-agent-skills-LICENSE.txt`）：

- test-driven-development
- debugging-and-error-recovery
- code-review-and-quality
- spec-driven-development
- planning-and-task-breakdown
- source-driven-development
- performance-optimization
- security-and-hardening
- browser-testing-and-debugging（原 browser-testing-with-devtools，已按本产品工具改写）

入库时只做了三件事：补 `version` / `license` / `compatibility` 与中文 `description`；
`browser-testing-and-debugging` 把 Chrome DevTools MCP 的能力映射到本产品内置浏览器工具，
并删去无法支持的取证（控制台全文、无障碍树）。正文其余内容保持原样（英文）。

本目录以 `_` 开头，技能扫描会跳过它（`SkillLibrary.ScanInstalled` 的约定）。
