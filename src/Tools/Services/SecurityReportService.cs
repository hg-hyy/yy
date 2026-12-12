using Core.Enums;
using Core.Models;
using System.Text;


namespace Tools.Services;

/// <summary>
/// 安全测试报告生成服务
/// 汇总 GVM、AWVS、AppScan、ClamAV、Nmap、Nuclei、火绒 的扫描结果
/// </summary>
public class SecurityReportService
{
    #region 工具结果导入

    /// <summary>
    /// 从GVM(OpenVAS)结果导入漏洞
    /// </summary>
    public List<UnifiedVulnerability> ImportFromGvm(List<GvmVulnerability> gvmResults, string target)
    {
        return gvmResults?.Select(g => new UnifiedVulnerability
        {
            Title = g.Name,
            Description = g.Description,
            // ★ 2026-11-05：CVSS 与 GVM 自带 Severity 取更高。
            //   原来只看 CVSS：解析失败（0）时 Critical 会被降成 Info，高危直接从报告里消失。
            Severity = (VulnSeverity)Math.Max(
                (int)MapCvssToSeverity(g.CvssScore),
                (int)MapGvmSeverity(g.Severity)),
            CveId = g.CveId,
            CvssScore = g.CvssScore,
            AffectedTarget = target,
            AffectedComponent = g.AffectedComponent,
            Port = g.Port?.ToString(),
            Protocol = g.Protocol,
            Evidence = g.Evidence,
            SourceTool = "GVM/OpenVAS",
            SourceCategory = "主机漏洞扫描",
            Remediation = g.Solution,
            References = g.References ?? new List<string>(),
            Tags = new List<string> { "infrastructure", "host-vuln" }
        }).ToList() ?? new List<UnifiedVulnerability>();
    }

    /// <summary>
    /// 从AWVS结果导入漏洞
    /// </summary>
    public List<UnifiedVulnerability> ImportFromAwvs(List<AwvsVulnerability> awvsResults, string target)
    {
        return awvsResults?.Select(a => new UnifiedVulnerability
        {
            Title = a.VulnName,
            Description = a.Description,
            Severity = MapAwvsSeverity(a.Severity),
            CveId = a.CveIds != null && a.CveIds.Any() ? string.Join(", ", a.CveIds) : a.CveId,
            CweId = a.CweId,
            CvssScore = a.CvssScore,
            AffectedTarget = target,
            AffectedComponent = a.AffectedUrl,
            Evidence = a.Request,
            SourceTool = "AWVS",
            SourceCategory = "Web应用扫描",
            Remediation = a.Recommendation,
            References = a.References ?? new List<string>(),
            Tags = new List<string> { "web", "dast" }
        }).ToList() ?? new List<UnifiedVulnerability>();
    }

    /// <summary>
    /// 从AppScan结果导入漏洞
    /// </summary>
    public List<UnifiedVulnerability> ImportFromAppScan(List<ScanIssue> appScanResults, string target)
    {
        return appScanResults?.Select(a => new UnifiedVulnerability
        {
            Title = a.IssueType,
            Description = a.Description,
            Severity = MapAppScanSeverity(a.Severity),
            CveId = a.CveIds != null && a.CveIds.Any() ? string.Join(", ", a.CveIds) : a.CveId,
            CweId = a.CweId,
            CvssScore = a.CvssScore,
            AffectedTarget = target,
            AffectedComponent = a.Url,
            Evidence = a.TrafficSnippet,
            SourceTool = "AppScan",
            SourceCategory = "Web应用扫描",
            Remediation = a.FixRecommendation,
            References = a.References ?? new List<string>(),
            Tags = new List<string> { "web", "dast" }
        }).ToList() ?? new List<UnifiedVulnerability>();
    }

    /// <summary>
    /// 从ClamAV结果导入威胁
    /// </summary>
    public List<UnifiedVulnerability> ImportFromClamAv(List<ClamAvThreat> clamResults, string target)
    {
        return clamResults?.Select(c => new UnifiedVulnerability
        {
            Title = $"恶意软件: {c.MalwareName}",
            Description = $"在文件 {c.FilePath} 中检测到恶意软件 {c.MalwareName}",
            // ★ 2026-11-05：原来一律 Critical。PUA/广告软件/EICAR 测试样本也报 Critical，
            //   会把真正要处理的木马/勒索软件淹没掉。按签名前缀分级。
            Severity = MapClamAvMalware(c.MalwareName),
            AffectedTarget = target,
            AffectedComponent = c.FilePath,
            Evidence = $"检测引擎: ClamAV | 签名: {c.SignatureName}",
            SourceTool = "ClamAV",
            SourceCategory = "恶意软件扫描",
            Remediation = "立即隔离或删除受感染文件，进行全盘扫描确认无其他感染",
            Tags = new List<string> { "malware", "antivirus" }
        }).ToList() ?? new List<UnifiedVulnerability>();
    }

    /// <summary>
    /// 从Nmap结果导入发现
    /// </summary>
    public List<UnifiedVulnerability> ImportFromNmap(List<NmapHostResult> nmapResults)
    {
        var vulns = new List<UnifiedVulnerability>();

        foreach (var host in nmapResults ?? new List<NmapHostResult>())
        {
            // 高危端口开放
            foreach (var port in host.OpenPorts ?? new List<NmapPort>())
            {
                if (IsHighRiskPort(port.PortNumber))
                {
                    vulns.Add(new UnifiedVulnerability
                    {
                        Title = $"高危端口开放: {port.PortNumber}/{port.Protocol}",
                        Description = $"主机 {host.IpAddress} 开放了高危端口 {port.PortNumber} ({port.ServiceName} {port.ServiceVersion})",
                        Severity = VulnSeverity.Medium,
                        AffectedTarget = host.IpAddress,
                        AffectedComponent = port.ServiceName,
                        Port = port.PortNumber.ToString(),
                        Protocol = port.Protocol,
                        Evidence = $"服务: {port.ServiceName} {port.ServiceVersion}",
                        SourceTool = "Nmap",
                        SourceCategory = "端口扫描",
                        Remediation = $"评估端口 {port.PortNumber} 是否必须开放，如非必要请关闭或限制访问来源",
                        Tags = new List<string> { "network", "port-scan" }
                    });
                }

                // 过时的服务版本
                if (!string.IsNullOrEmpty(port.ServiceVersion) && IsOutdatedService(port.ServiceName, port.ServiceVersion))
                {
                    vulns.Add(new UnifiedVulnerability
                    {
                        Title = $"过时服务版本: {port.ServiceName} {port.ServiceVersion}",
                        Description = $"主机 {host.IpAddress} 运行的 {port.ServiceName} 版本 {port.ServiceVersion} 已过时，可能存在已知漏洞",
                        Severity = VulnSeverity.High,
                        AffectedTarget = host.IpAddress,
                        AffectedComponent = $"{port.ServiceName} {port.ServiceVersion}",
                        Port = port.PortNumber.ToString(),
                        SourceTool = "Nmap",
                        SourceCategory = "端口扫描",
                        Remediation = $"升级 {port.ServiceName} 到最新稳定版本",
                        Tags = new List<string> { "network", "outdated" }
                    });
                }
            }

            // Nmap脚本扫描结果
            foreach (var script in host.ScriptResults ?? new List<NmapScriptResult>())
            {
                if (script.IsVulnerable)
                {
                    vulns.Add(new UnifiedVulnerability
                    {
                        Title = script.VulnName ?? script.ScriptId,
                        Description = script.Output,
                        Severity = MapNmapScriptSeverity(script),
                        CveId = script.CveId,
                        AffectedTarget = host.IpAddress,
                        Port = script.Port?.ToString(),
                        Evidence = script.Output,
                        SourceTool = "Nmap",
                        SourceCategory = "端口扫描",
                        Remediation = script.Remediation,
                        Tags = new List<string> { "network", "nse-script" }
                    });
                }
            }
        }

        return vulns;
    }

    /// <summary>
    /// 从Nuclei结果导入漏洞
    /// </summary>
    public List<UnifiedVulnerability> ImportFromNuclei(List<NucleiResult> nucleiResults, string target)
    {
        return nucleiResults?.Select(n => new UnifiedVulnerability
        {
            Title = n.TemplateName ?? n.TemplateId,
            Description = n.Description ?? n.MatchedContent,
            Severity = MapNucleiSeverity(n.Severity),
            CveId = n.CveId,
            CweId = n.CweId,
            CvssScore = n.CvssScore,
            AffectedTarget = target,
            AffectedComponent = n.MatchedUrl,
            Evidence = n.ExtractedResults ?? n.MatchedContent,
            // 模板扫描经常没有 CVE，用 TemplateId 作为外部标识，供跨工具去重使用
            ExternalId = n.TemplateId ?? "",
            SourceTool = "Nuclei",
            SourceCategory = "漏洞验证扫描",
            Remediation = n.Remediation,
            References = n.References ?? new List<string>(),
            Tags = n.Tags ?? new List<string> { "nuclei" }
        }).ToList() ?? new List<UnifiedVulnerability>();
    }

    /// <summary>
    /// 从火绒结果导入威胁
    /// </summary>
    public List<UnifiedVulnerability> ImportFromHuorong(List<HuorongThreat> huorongResults, string target)
    {
        return huorongResults?.Select(h => new UnifiedVulnerability
        {
            Title = $"威胁检测: {h.ThreatName}",
            Description = $"火绒安全检测到威胁 {h.ThreatName}，文件: {h.FilePath}",
            Severity = MapHuorongSeverity(h.Severity),
            AffectedTarget = target,
            AffectedComponent = h.FilePath,
            Evidence = $"威胁类型: {h.ThreatType} | 哈希: {h.FileHash}",
            SourceTool = "火绒安全",
            SourceCategory = "终端安全扫描",
            Remediation = GetHuorongRemediation(h.ThreatType),
            Tags = new List<string> { "endpoint", "antivirus", h.ThreatType.ToString().ToLower() }
        }).ToList() ?? new List<UnifiedVulnerability>();
    }

    #endregion

    #region 报告生成

    /// <summary>
    /// 生成安全测试报告
    /// </summary>
    public SecurityTestReport GenerateReport(SecurityReportInput input)
    {
        var report = new SecurityTestReport
        {
            ProjectName = input.ProjectName,
            ProjectVersion = input.ProjectVersion,
            TargetEnvironment = input.TargetEnvironment,
            TestedBy = input.TestedBy,
            TestStartTime = input.TestStartTime,
            TestEndTime = input.TestEndTime,
            TestScope = input.TestScope
        };

        // 汇总各工具结果
        var allVulns = new List<UnifiedVulnerability>();

        if (input.GvmResults != null)
        {
            var gvmVulns = ImportFromGvm(input.GvmResults, input.GvmTarget);
            allVulns.AddRange(gvmVulns);
            report.ToolSummaries.Add(BuildToolSummary("GVM/OpenVAS", "主机漏洞扫描", input.GvmTarget, input.GvmScanTime, gvmVulns));
        }

        if (input.AwvsResults != null)
        {
            var awvsVulns = ImportFromAwvs(input.AwvsResults, input.AwvsTarget);
            allVulns.AddRange(awvsVulns);
            report.ToolSummaries.Add(BuildToolSummary("AWVS", "Web应用扫描", input.AwvsTarget, input.AwvsScanTime, awvsVulns));
        }

        if (input.AppScanResults != null)
        {
            var appScanVulns = ImportFromAppScan(input.AppScanResults, input.AppScanTarget);
            allVulns.AddRange(appScanVulns);
            report.ToolSummaries.Add(BuildToolSummary("AppScan", "Web应用扫描", input.AppScanTarget, input.AppScanScanTime, appScanVulns));
        }

        if (input.ClamAvResults != null)
        {
            var clamVulns = ImportFromClamAv(input.ClamAvResults, input.ClamAvTarget);
            allVulns.AddRange(clamVulns);
            report.ToolSummaries.Add(BuildToolSummary("ClamAV", "恶意软件扫描", input.ClamAvTarget, input.ClamAvScanTime, clamVulns));
        }

        if (input.NmapResults != null)
        {
            var nmapVulns = ImportFromNmap(input.NmapResults);
            allVulns.AddRange(nmapVulns);
            report.ToolSummaries.Add(BuildToolSummary("Nmap", "端口扫描", input.NmapTarget, input.NmapScanTime, nmapVulns));
        }

        if (input.NucleiResults != null)
        {
            var nucleiVulns = ImportFromNuclei(input.NucleiResults, input.NucleiTarget);
            allVulns.AddRange(nucleiVulns);
            report.ToolSummaries.Add(BuildToolSummary("Nuclei", "漏洞验证扫描", input.NucleiTarget, input.NucleiScanTime, nucleiVulns));
        }

        if (input.HuorongResults != null)
        {
            var huorongVulns = ImportFromHuorong(input.HuorongResults, input.HuorongTarget);
            allVulns.AddRange(huorongVulns);
            report.ToolSummaries.Add(BuildToolSummary("火绒安全", "终端安全扫描", input.HuorongTarget, input.HuorongScanTime, huorongVulns));
        }

        // 去重合并（基于CVE和目标）
        report.Vulnerabilities = DeduplicateVulnerabilities(allVulns);

        // 计算风险评分
        report.RiskScore = CalculateRiskScore(report.Vulnerabilities);

        // 生成修复建议
        report.Remediations = GenerateRemediations(report.Vulnerabilities);

        // 合规性检查
        report.ComplianceResults = RunComplianceChecks(report.Vulnerabilities);

        // 生成摘要
        report.ExecutiveSummary = GenerateExecutiveSummary(report);
        report.KeyFindings = GenerateKeyFindings(report);
        report.ImmediateActions = GenerateImmediateActions(report);

        return report;
    }

    #endregion

    #region 风险评分

    private double CalculateRiskScore(List<UnifiedVulnerability> vulns)
    {
        if (vulns.Count == 0) return 0;

        // 加权评分
        double score = 0;
        score += vulns.Count(v => v.Severity == VulnSeverity.Critical) * 25;
        score += vulns.Count(v => v.Severity == VulnSeverity.High) * 15;
        score += vulns.Count(v => v.Severity == VulnSeverity.Medium) * 8;
        score += vulns.Count(v => v.Severity == VulnSeverity.Low) * 3;
        score += vulns.Count(v => v.Severity == VulnSeverity.Info) * 1;

        // 多工具交叉验证加权
        var crossValidated = vulns.Where(v => !string.IsNullOrEmpty(v.CveId))
            .GroupBy(v => v.CveId)
            .Where(g => g.Select(v => v.SourceTool).Distinct().Count() > 1)
            .Count();
        score += crossValidated * 10;

        // 归一化到0-100
        return Math.Min(100, score);
    }

    #endregion

    #region 修复建议生成

    private List<RemediationItem> GenerateRemediations(List<UnifiedVulnerability> vulns)
    {
        var remediations = new List<RemediationItem>();

        // 按类别和严重程度分组生成建议
        var criticalVulns = vulns.Where(v => v.Severity == VulnSeverity.Critical).ToList();
        var highVulns = vulns.Where(v => v.Severity == VulnSeverity.High).ToList();
        var mediumVulns = vulns.Where(v => v.Severity == VulnSeverity.Medium).ToList();

        // 1. 恶意软件处理（最高优先级）
        var malwareVulns = vulns.Where(v => v.Tags.Contains("malware") || v.Tags.Contains("antivirus")).ToList();
        if (malwareVulns.Any())
        {
            remediations.Add(new RemediationItem
            {
                Priority = 1,
                Category = "恶意软件清除",
                Title = "立即处理检测到的恶意软件",
                Description = $"共检测到 {malwareVulns.Count} 个恶意软件/威胁文件，需要立即隔离处理",
                DetailedSteps = @"1. 立即断开受感染主机的网络连接
2. 使用安全工具隔离或删除受感染文件
3. 检查系统启动项、计划任务是否被篡改
4. 检查是否有异常网络连接或进程
5. 进行全盘深度扫描确认无残留
6. 检查其他主机是否有横向传播迹象
7. 恢复后更新所有安全软件病毒库
8. 分析感染源头，加强入口防护",
                AffectedCount = malwareVulns.Count,
                EstimatedEffortDays = 1,
                RelatedVulnIds = malwareVulns.Select(v => v.Id).ToList(),
                Responsible = "安全运维"
            });
        }

        // 2. 严重漏洞修复
        if (criticalVulns.Any())
        {
            // 按组件分组
            var byComponent = criticalVulns.GroupBy(v => v.AffectedComponent ?? v.AffectedTarget);
            foreach (var group in byComponent)
            {
                var cveList = group.Where(v => !string.IsNullOrEmpty(v.CveId)).Select(v => v.CveId).Distinct().ToList();
                remediations.Add(new RemediationItem
                {
                    Priority = 1,
                    Category = "严重漏洞修复",
                    Title = $"修复 {group.Key} 的严重漏洞",
                    Description = $"组件 {group.Key} 存在 {group.Count()} 个严重漏洞" +
                                  (cveList.Any() ? $"，包含CVE: {string.Join(", ", cveList.Take(5))}" : ""),
                    DetailedSteps = GenerateDetailedFixSteps(group.ToList()),
                    AffectedCount = group.Count(),
                    EstimatedEffortDays = Math.Max(1, group.Count()),
                    RelatedVulnIds = group.Select(v => v.Id).ToList(),
                    Responsible = "开发/运维"
                });
            }
        }

        // 3. Web应用漏洞修复
        var webVulns = vulns.Where(v => v.Tags.Contains("web") && v.Severity >= VulnSeverity.Medium).ToList();
        if (webVulns.Any())
        {
            var webCategories = CategorizeWebVulns(webVulns);
            foreach (var category in webCategories)
            {
                remediations.Add(new RemediationItem
                {
                    Priority = category.Value.Any(v => v.Severity == VulnSeverity.Critical) ? 1 : 2,
                    Category = "Web应用安全",
                    Title = $"修复{category.Key}类漏洞",
                    Description = $"共发现 {category.Value.Count} 个{category.Key}相关漏洞",
                    DetailedSteps = GetWebVulnFixGuide(category.Key, category.Value),
                    AffectedCount = category.Value.Count,
                    EstimatedEffortDays = Math.Max(1, category.Value.Count / 2),
                    RelatedVulnIds = category.Value.Select(v => v.Id).ToList(),
                    Responsible = "开发团队"
                });
            }
        }

        // 4. 网络安全加固
        var networkVulns = vulns.Where(v => v.Tags.Contains("network")).ToList();
        if (networkVulns.Any())
        {
            remediations.Add(new RemediationItem
            {
                Priority = networkVulns.Any(v => v.Severity >= VulnSeverity.High) ? 2 : 3,
                Category = "网络安全加固",
                Title = "网络层安全加固",
                Description = $"发现 {networkVulns.Count} 个网络层安全问题，包括高危端口开放、过时服务等",
                DetailedSteps = @"1. 审查所有开放端口，关闭非必要服务端口
2. 对必须开放的端口配置访问控制列表(ACL)
3. 升级所有过时的网络服务到最新版本
4. 配置防火墙规则，限制入站/出站流量
5. 启用网络入侵检测系统(IDS/IPS)
6. 对管理端口(SSH/RDP)启用双因素认证
7. 定期进行端口扫描验证安全策略有效性
8. 配置网络分段，隔离敏感系统",
                AffectedCount = networkVulns.Count,
                EstimatedEffortDays = 3,
                RelatedVulnIds = networkVulns.Select(v => v.Id).ToList(),
                Responsible = "网络运维"
            });
        }

        // 5. 主机漏洞修补
        var hostVulns = vulns.Where(v => v.Tags.Contains("infrastructure") || v.Tags.Contains("host-vuln")).ToList();
        if (hostVulns.Any())
        {
            remediations.Add(new RemediationItem
            {
                Priority = hostVulns.Any(v => v.Severity >= VulnSeverity.High) ? 2 : 3,
                Category = "主机安全加固",
                Title = "操作系统及组件漏洞修补",
                Description = $"发现 {hostVulns.Count} 个主机层面漏洞，需要进行补丁更新和安全加固",
                DetailedSteps = @"1. 对所有受影响主机进行补丁评估
2. 在测试环境验证补丁兼容性
3. 制定补丁部署计划（按严重程度排序）
4. 部署安全补丁并验证服务正常
5. 关闭不必要的系统服务
6. 加固操作系统安全配置（参考CIS基准）
7. 配置主机防火墙规则
8. 启用安全审计日志",
                AffectedCount = hostVulns.Count,
                EstimatedEffortDays = 5,
                RelatedVulnIds = hostVulns.Select(v => v.Id).ToList(),
                Responsible = "系统运维"
            });
        }

        // 6. 终端安全加固
        var endpointVulns = vulns.Where(v => v.Tags.Contains("endpoint")).ToList();
        if (endpointVulns.Any())
        {
            remediations.Add(new RemediationItem
            {
                Priority = 2,
                Category = "终端安全",
                Title = "终端安全防护加固",
                Description = $"终端安全扫描发现 {endpointVulns.Count} 个安全问题",
                DetailedSteps = @"1. 确保所有终端安装并启用安全防护软件
2. 更新病毒库到最新版本
3. 开启实时防护和行为检测功能
4. 配置USB设备管控策略
5. 启用应用程序白名单机制
6. 定期执行全盘扫描（建议每周一次）
7. 配置终端日志上报到集中管理平台
8. 对高风险终端进行重点监控",
                AffectedCount = endpointVulns.Count,
                EstimatedEffortDays = 2,
                RelatedVulnIds = endpointVulns.Select(v => v.Id).ToList(),
                Responsible = "安全运维"
            });
        }

        // 7. 低危问题和信息类建议
        var lowVulns = vulns.Where(v => v.Severity <= VulnSeverity.Low).ToList();
        if (lowVulns.Any())
        {
            remediations.Add(new RemediationItem
            {
                Priority = 4,
                Category = "安全加固建议",
                Title = "低风险问题和安全加固建议",
                Description = $"共 {lowVulns.Count} 个低风险或信息类发现，建议在后续迭代中逐步修复",
                DetailedSteps = @"1. 移除不必要的HTTP响应头信息泄露
2. 配置安全相关HTTP头（CSP, X-Frame-Options等）
3. 禁用目录列表功能
4. 移除默认页面和示例文件
5. 加固Cookie安全属性（HttpOnly, Secure, SameSite）
6. 配置适当的CORS策略
7. 启用HSTS强制HTTPS
8. 定期审查和更新安全配置",
                AffectedCount = lowVulns.Count,
                EstimatedEffortDays = 5,
                RelatedVulnIds = lowVulns.Select(v => v.Id).ToList(),
                Responsible = "开发/运维"
            });
        }

        return remediations.OrderBy(r => r.Priority).ToList();
    }

    private string GenerateDetailedFixSteps(List<UnifiedVulnerability> vulns)
    {
        var sb = new StringBuilder();
        sb.AppendLine("修复步骤：");
        sb.AppendLine("1. 确认漏洞影响范围和业务影响");
        sb.AppendLine("2. 在测试环境复现并验证漏洞");

        var hasCve = vulns.Any(v => !string.IsNullOrEmpty(v.CveId));
        if (hasCve)
        {
            sb.AppendLine("3. 查询CVE对应的官方补丁或修复版本");
            sb.AppendLine("4. 在测试环境部署补丁并验证功能正常");
            sb.AppendLine("5. 制定生产环境部署计划（含回滚方案）");
            sb.AppendLine("6. 部署修复并验证漏洞已消除");
        }
        else
        {
            sb.AppendLine("3. 根据漏洞类型制定修复方案");
            sb.AppendLine("4. 实施修复并在测试环境验证");
            sb.AppendLine("5. 部署到生产环境");
        }

        sb.AppendLine($"{(hasCve ? "7" : "6")}. 使用扫描工具复测确认修复有效");
        sb.AppendLine();

        // 列出具体漏洞的修复建议
        foreach (var vuln in vulns.Where(v => !string.IsNullOrEmpty(v.Remediation)).Take(10))
        {
            sb.AppendLine($"  [{vuln.Id}] {vuln.Title}:");
            sb.AppendLine($"    {vuln.Remediation}");
        }

        return sb.ToString();
    }

    #endregion

    #region 合规性检查

    private List<ComplianceCheckResult> RunComplianceChecks(List<UnifiedVulnerability> vulns)
    {
        var results = new List<ComplianceCheckResult>();

        // OWASP Top 10 检查
        results.AddRange(CheckOwaspTop10(vulns));

        // 等保2.0基本要求检查
        results.AddRange(CheckMLPS(vulns));

        return results;
    }

    private List<ComplianceCheckResult> CheckOwaspTop10(List<UnifiedVulnerability> vulns)
    {
        var results = new List<ComplianceCheckResult>();
        var webVulns = vulns.Where(v => v.Tags.Contains("web")).ToList();

        var owaspChecks = new Dictionary<string, Func<List<UnifiedVulnerability>, bool>>
        {
            ["A01:2021-权限控制失效"] = v => !v.Any(x => ContainsKeyword(x, "access control", "authorization", "privilege", "idor")),
            ["A02:2021-加密机制失效"] = v => !v.Any(x => ContainsKeyword(x, "ssl", "tls", "crypto", "cipher", "certificate", "https")),
            ["A03:2021-注入"] = v => !v.Any(x => ContainsKeyword(x, "injection", "sql", "xss", "command injection", "ldap")),
            ["A04:2021-不安全设计"] = v => !v.Any(x => ContainsKeyword(x, "insecure design", "business logic")),
            ["A05:2021-安全配置错误"] = v => !v.Any(x => ContainsKeyword(x, "misconfiguration", "default", "directory listing", "error message")),
            ["A06:2021-自带缺陷和过时组件"] = v => !v.Any(x => ContainsKeyword(x, "outdated", "vulnerable component", "cve-")),
            ["A07:2021-身份识别和认证失败"] = v => !v.Any(x => ContainsKeyword(x, "authentication", "session", "password", "brute force")),
            ["A08:2021-软件和数据完整性故障"] = v => !v.Any(x => ContainsKeyword(x, "integrity", "deserialization", "ci/cd")),
            ["A09:2021-安全日志和监控失败"] = v => !v.Any(x => ContainsKeyword(x, "logging", "monitoring", "audit")),
            ["A10:2021-服务端请求伪造"] = v => !v.Any(x => ContainsKeyword(x, "ssrf", "server-side request"))
        };

        foreach (var check in owaspChecks)
        {
            var passed = check.Value(webVulns);
            var related = webVulns.Where(v => IsRelatedToOwaspCategory(v, check.Key)).Select(v => v.Id).ToList();

            results.Add(new ComplianceCheckResult
            {
                Standard = "OWASP Top 10 (2021)",
                CheckItem = check.Key,
                IsPassed = passed,
                Details = passed ? "未发现相关漏洞" : $"发现 {related.Count} 个相关漏洞",
                RelatedVulnIds = related
            });
        }

        return results;
    }

    private List<ComplianceCheckResult> CheckMLPS(List<UnifiedVulnerability> vulns)
    {
        var results = new List<ComplianceCheckResult>();

        // 等保2.0三级基本要求（简化）
        var mlpsChecks = new (string Item, Func<List<UnifiedVulnerability>, bool> Check, string PassMsg, string FailMsg)[]
        {
                ("网络安全-边界防护", v => !v.Any(x => x.Tags.Contains("network") && x.Severity >= VulnSeverity.High),
                    "网络边界防护满足要求", "存在高危网络安全问题"),
                ("网络安全-入侵防范", v => !v.Any(x => ContainsKeyword(x, "intrusion", "exploit")),
                    "未发现入侵相关漏洞", "存在可被利用的入侵漏洞"),
                ("主机安全-漏洞修补", v => !v.Any(x => x.Tags.Contains("host-vuln") && x.Severity >= VulnSeverity.High),
                    "主机漏洞修补满足要求", "存在未修补的高危主机漏洞"),
                ("主机安全-恶意代码防范", v => !v.Any(x => x.Tags.Contains("malware")),
                    "未发现恶意代码", "检测到恶意代码"),
                ("应用安全-注入攻击防护", v => !v.Any(x => ContainsKeyword(x, "injection", "sql")),
                    "未发现注入漏洞", "存在注入类漏洞"),
                ("应用安全-跨站脚本防护", v => !v.Any(x => ContainsKeyword(x, "xss", "cross-site scripting")),
                    "未发现XSS漏洞", "存在跨站脚本漏洞"),
                ("数据安全-传输加密", v => !v.Any(x => ContainsKeyword(x, "ssl", "tls", "plaintext", "unencrypted")),
                    "数据传输加密满足要求", "存在数据传输安全问题")
        };

        foreach (var check in mlpsChecks)
        {
            var passed = check.Check(vulns);
            results.Add(new ComplianceCheckResult
            {
                Standard = "等保2.0三级",
                CheckItem = check.Item,
                IsPassed = passed,
                Details = passed ? check.PassMsg : check.FailMsg
            });
        }

        return results;
    }

    #endregion

    #region 摘要生成

    private string GenerateExecutiveSummary(SecurityTestReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"本次安全测试于 {report.TestStartTime:yyyy-MM-dd} 至 {report.TestEndTime:yyyy-MM-dd} 期间执行，");
        sb.AppendLine($"使用 {report.ToolSummaries.Count} 种安全扫描工具对 {report.TestScope} 进行了全面安全评估。");
        sb.AppendLine();
        sb.AppendLine($"共发现安全漏洞 {report.TotalVulnerabilities} 个，其中严重 {report.CriticalCount} 个、");
        sb.AppendLine($"高危 {report.HighCount} 个、中危 {report.MediumCount} 个、低危 {report.LowCount} 个、信息 {report.InfoCount} 个。");
        sb.AppendLine();
        sb.AppendLine($"综合风险评分: {report.RiskScore:F0}/100 ({report.RiskLevel})");
        sb.AppendLine();

        if (report.CriticalCount > 0 || report.HighCount > 0)
        {
            sb.AppendLine("⚠️ 存在严重/高危漏洞，建议立即启动修复流程。");
        }
        else if (report.MediumCount > 0)
        {
            sb.AppendLine("存在中等风险漏洞，建议在下一个迭代周期内完成修复。");
        }
        else
        {
            sb.AppendLine("整体安全状况良好，建议持续关注并定期复测。");
        }

        return sb.ToString();
    }

    private List<string> GenerateKeyFindings(SecurityTestReport report)
    {
        var findings = new List<string>();

        if (report.CriticalCount > 0)
            findings.Add($"发现 {report.CriticalCount} 个严重漏洞，可能导致系统被完全控制");

        if (report.Vulnerabilities.Any(v => v.Tags.Contains("malware")))
            findings.Add("检测到恶意软件，系统可能已被入侵");

        var sqlInjection = report.Vulnerabilities.Where(v => ContainsKeyword(v, "sql injection")).ToList();
        if (sqlInjection.Any())
            findings.Add($"发现 {sqlInjection.Count} 个SQL注入漏洞，可能导致数据泄露");

        var rce = report.Vulnerabilities.Where(v => ContainsKeyword(v, "remote code execution", "rce")).ToList();
        if (rce.Any())
            findings.Add($"发现 {rce.Count} 个远程代码执行漏洞，攻击者可远程控制服务器");

        var highRiskPorts = report.Vulnerabilities.Where(v => v.Tags.Contains("network") && v.Severity >= VulnSeverity.Medium).ToList();
        if (highRiskPorts.Any())
            findings.Add($"发现 {highRiskPorts.Count} 个网络层安全问题，包括高危端口暴露");

        var outdated = report.Vulnerabilities.Where(v => v.Tags.Contains("outdated")).ToList();
        if (outdated.Any())
            findings.Add($"发现 {outdated.Count} 个过时组件，存在已知漏洞风险");

        // 合规性发现
        var failedCompliance = report.ComplianceResults.Where(c => !c.IsPassed).ToList();
        if (failedCompliance.Any())
            findings.Add($"合规性检查中有 {failedCompliance.Count} 项不满足要求");

        if (!findings.Any())
            findings.Add("未发现重大安全问题，整体安全状况良好");

        return findings;
    }

    private List<string> GenerateImmediateActions(SecurityTestReport report)
    {
        var actions = new List<string>();

        if (report.Vulnerabilities.Any(v => v.Tags.Contains("malware")))
            actions.Add("【紧急】立即隔离受感染主机，清除恶意软件");

        if (report.CriticalCount > 0)
            actions.Add("【紧急】24小时内修复所有严重漏洞");

        if (report.HighCount > 0)
            actions.Add("【高优先】72小时内修复所有高危漏洞");

        if (report.Vulnerabilities.Any(v => ContainsKeyword(v, "sql injection")))
            actions.Add("【紧急】修复SQL注入漏洞，对所有数据库查询使用参数化");

        if (report.Vulnerabilities.Any(v => ContainsKeyword(v, "remote code execution")))
            actions.Add("【紧急】修复远程代码执行漏洞，限制服务器出站连接");

        var dangerousPorts = report.Vulnerabilities
            .Where(v => v.SourceTool == "Nmap" && v.Severity >= VulnSeverity.Medium)
            .Select(v => v.Port).Distinct().ToList();
        if (dangerousPorts.Any())
            actions.Add($"【高优先】关闭或限制高危端口: {string.Join(", ", dangerousPorts.Take(10))}");

        if (report.Vulnerabilities.Any(v => v.Tags.Contains("outdated")))
            actions.Add("【高优先】升级所有过时的服务和组件到最新版本");

        if (!actions.Any())
            actions.Add("当前无需紧急处理的安全问题，建议保持定期扫描");

        return actions;
    }

    #endregion

    #region 去重合并

    private List<UnifiedVulnerability> DeduplicateVulnerabilities(List<UnifiedVulnerability> vulns)
    {
        if (vulns == null || vulns.Count == 0) return new List<UnifiedVulnerability>();

        // ★ 2026-11-05：去重键里的目标必须**规范化**。
        //   原来直接用 AffectedTarget 原串：GVM 是用户填的 192.168.1.5，Nuclei 是
        //   http://192.168.1.5:8080/login，两边永远对不上 —— 同一漏洞既不会合并，
        //   那个"多工具交叉验证"的标签也永远打不出来。
        return vulns
            .GroupBy(v => new
            {
                Target = NormalizeTarget(v.AffectedTarget),
                Key = !string.IsNullOrEmpty(v.CveId)
                    ? v.CveId
                    : (!string.IsNullOrEmpty(v.ExternalId) ? "ext:" + v.ExternalId : (v.Title ?? "")),
            })
            .Select(group =>
            {
                // 同一漏洞取最严重的那条作主记录，CVSS 作次级排序
                var primary = group.OrderByDescending(x => x.Severity)
                                   .ThenByDescending(x => x.CvssScore)
                                   .First();

                var tools = group.Select(x => x.SourceTool)
                                 .Where(x => !string.IsNullOrWhiteSpace(x))
                                 .Distinct()
                                 .ToList();

                if (tools.Count > 1)
                {
                    primary.SourceTool = string.Join(" + ", tools);
                    if (!primary.Tags.Contains("multi-tool-verified"))
                        primary.Tags.Add("multi-tool-verified");
                }

                return primary;
            })
            .OrderByDescending(v => v.Severity)
            .ToList();
    }

    /// <summary>
    /// 目标规范化：只保留 host[:port]，用于跨工具比对。
    /// 去 scheme / path / query / userinfo，去掉默认端口（80/443）。
    /// 非 URL（ClamAV 的文件路径等）按小写原样返回。
    /// </summary>
    private static string NormalizeTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "";

        var t = target.Trim().ToLowerInvariant();

        var scheme = t.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) t = t[(scheme + 3)..];

        var slash = t.IndexOf('/');
        if (slash >= 0) t = t[..slash];

        var at = t.IndexOf('@');
        if (at >= 0) t = t[(at + 1)..];

        // 默认端口归一：http://a.com:80 与 http://a.com 视为同一目标
        if (t.EndsWith(":80", StringComparison.Ordinal) || t.EndsWith(":443", StringComparison.Ordinal))
            t = t[..t.LastIndexOf(':')];

        return t;
    }

    #endregion

    #region 辅助方法

    private ToolScanSummary BuildToolSummary(string toolName, string category, string target,
        (DateTime Start, DateTime End)? scanTime, List<UnifiedVulnerability> vulns)
    {
        return new ToolScanSummary
        {
            ToolName = toolName,
            ToolCategory = category,
            TargetScanned = target,
            ScanStartTime = scanTime?.Start ?? DateTime.Now,
            ScanEndTime = scanTime?.End ?? DateTime.Now,
            IsCompleted = true,
            TotalFindings = vulns.Count,
            CriticalCount = vulns.Count(v => v.Severity == VulnSeverity.Critical),
            HighCount = vulns.Count(v => v.Severity == VulnSeverity.High),
            MediumCount = vulns.Count(v => v.Severity == VulnSeverity.Medium),
            LowCount = vulns.Count(v => v.Severity == VulnSeverity.Low),
            InfoCount = vulns.Count(v => v.Severity == VulnSeverity.Info)
        };
    }

    private VulnSeverity MapCvssToSeverity(double cvss)
    {
        return cvss switch
        {
            >= 9.0 => VulnSeverity.Critical,
            >= 7.0 => VulnSeverity.High,
            >= 4.0 => VulnSeverity.Medium,
            >= 0.1 => VulnSeverity.Low,
            _ => VulnSeverity.Info
        };
    }

    /// <summary>GVM 自带的五档 → 统一五档（None/Log 归 Info）。</summary>
    private VulnSeverity MapGvmSeverity(GvmSeverity severity) => severity switch
    {
        GvmSeverity.Critical => VulnSeverity.Critical,
        GvmSeverity.High => VulnSeverity.High,
        GvmSeverity.Medium => VulnSeverity.Medium,
        GvmSeverity.Low => VulnSeverity.Low,
        _ => VulnSeverity.Info,
    };

    private VulnSeverity MapAwvsSeverity(AwvsSeverity Severity)
    {
        return Severity switch
        {
            AwvsSeverity.Critical => VulnSeverity.Critical,
            AwvsSeverity.High => VulnSeverity.High,
            AwvsSeverity.Medium => VulnSeverity.Medium,
            AwvsSeverity.Info => VulnSeverity.Info,   // 2026-11-05：原来升成 Low，导致 AWVS 低危虚高
            _ => VulnSeverity.Info
        };
    }


    private VulnSeverity MapAppScanSeverity(ScanSeverity severity)
    {
        return severity switch
        {
            ScanSeverity.Critical => VulnSeverity.Critical,
            ScanSeverity.High => VulnSeverity.High,
            ScanSeverity.Medium => VulnSeverity.Medium,
            ScanSeverity.Low => VulnSeverity.Low,
            _ => VulnSeverity.Info
        };
    }

    /// <summary>
    /// ClamAV 签名名 → 严重度（2026-11-05）。ClamAV 本身不给等级，只能按签名家族判断：
    /// PUA/广告/风险软件 → 中危；钓鱼/启发式 → 高危；EICAR 是测试样本，归信息级；
    /// 其余（木马/后门/勒索/蠕虫/漏洞利用）才是严重。
    /// </summary>
    private static VulnSeverity MapClamAvMalware(string malwareName)
    {
        var n = (malwareName ?? "").ToLowerInvariant();

        if (n.Contains("eicar")) return VulnSeverity.Info;

        if (n.StartsWith("pua.")
            || n.Contains("adware")
            || n.Contains("spyware")
            || n.Contains("tracking")
            || n.Contains("riskware")
            || n.Contains("tool.")
            || n.Contains("unwanted"))
            return VulnSeverity.Medium;

        if (n.Contains("phishing") || n.Contains("heuristic")) return VulnSeverity.High;

        return VulnSeverity.Critical;
    }

    private VulnSeverity MapNucleiSeverity(string severity)
    {
        return severity?.ToLower() switch
        {
            "critical" => VulnSeverity.Critical,
            "high" => VulnSeverity.High,
            "medium" => VulnSeverity.Medium,
            "low" => VulnSeverity.Low,
            _ => VulnSeverity.Info
        };
    }

    private VulnSeverity MapNmapScriptSeverity(NmapScriptResult script)
    {
        if (script.CvssScore > 0)
            return MapCvssToSeverity(script.CvssScore);
        return script.RiskLevel?.ToLower() switch
        {
            "high" => VulnSeverity.High,
            "medium" => VulnSeverity.Medium,
            _ => VulnSeverity.Low
        };
    }

    private VulnSeverity MapHuorongSeverity(ThreatSeverity severity)
    {
        return severity switch
        {
            ThreatSeverity.Critical => VulnSeverity.Critical,
            ThreatSeverity.High => VulnSeverity.High,
            ThreatSeverity.Medium => VulnSeverity.Medium,
            ThreatSeverity.Low => VulnSeverity.Low,
            _ => VulnSeverity.Info
        };
    }


    private string GetHuorongRemediation(string threatType)
    {
        return threatType switch
        {
            "病毒" => "使用安全软件清除病毒文件，检查系统完整性，更新病毒库后全盘扫描",
            "木马" => "立即隔离受感染主机，清除木马文件，检查是否有后门残留，修改所有相关密码",
            "蠕虫" => "断开网络连接，清除蠕虫文件，修补传播利用的漏洞，检查局域网内其他主机",
            "勒索软件" => "立即断网隔离，不要支付赎金，使用备份恢复数据，彻底清除后重建系统",
            "广告" => "卸载相关广告软件，检查浏览器插件，清理注册表残留",
            "风险软件" => "建议重装系统，Rootkit可能已深度感染内核，常规清除不可靠",
            "黑客工具" => "清除后门文件，检查所有账户和SSH密钥，审计系统日志确认入侵范围",
            _ => "隔离可疑文件，使用多引擎扫描确认，根据结果决定清除或放行"
        };
    }

    private bool IsHighRiskPort(int port)
    {
        var highRiskPorts = new HashSet<int>
            {
                21, 23, 25, 69, 111, 135, 137, 138, 139, 445,
                512, 513, 514, 1433, 1521, 2049, 3306, 3389,
                5432, 5900, 5901, 6379, 8080, 8443, 9200, 11211,
                27017, 50000
            };
        return highRiskPorts.Contains(port);
    }

    private bool IsOutdatedService(string serviceName, string version)
    {
        // 简化的过时版本检测
        var outdatedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["apache"] = "2.4.50",
            ["nginx"] = "1.20",
            ["openssh"] = "8.0",
            ["openssl"] = "1.1.1",
            ["mysql"] = "5.7",
            ["postgresql"] = "12",
            ["php"] = "7.4",
            ["tomcat"] = "8.5"
        };

        foreach (var entry in outdatedVersions)
        {
            if (serviceName.Contains(entry.Key, StringComparison.OrdinalIgnoreCase))
            {
                // 简单版本比较
                if (CompareVersions(version, entry.Value) < 0)
                    return true;
            }
        }
        return false;
    }

    private int CompareVersions(string v1, string v2)
    {
        try
        {
            // 提取版本号数字部分
            var parts1 = ExtractVersionNumbers(v1);
            var parts2 = ExtractVersionNumbers(v2);

            for (int i = 0; i < Math.Max(parts1.Length, parts2.Length); i++)
            {
                var p1 = i < parts1.Length ? parts1[i] : 0;
                var p2 = i < parts2.Length ? parts2[i] : 0;
                if (p1 != p2) return p1.CompareTo(p2);
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private int[] ExtractVersionNumbers(string version)
    {
        var numbers = new List<int>();
        var current = "";
        foreach (var c in version)
        {
            if (char.IsDigit(c) || c == '.')
                current += c;
            else if (current.Length > 0)
                break;
        }
        return current.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s, out var n) ? n : 0)
            .ToArray();
    }

    private bool ContainsKeyword(UnifiedVulnerability vuln, params string[] keywords)
    {
        var searchText = $"{vuln.Title} {vuln.Description} {vuln.CveId} {vuln.CweId}".ToLower();
        return keywords.Any(k => searchText.Contains(k.ToLower()));
    }

    private bool IsRelatedToOwaspCategory(UnifiedVulnerability vuln, string category)
    {
        var keywords = category.ToLower() switch
        {
            var k when k.Contains("权限控制") => new[] { "access control", "authorization", "privilege", "idor", "insecure direct" },
            var k when k.Contains("加密机制") => new[] { "ssl", "tls", "crypto", "cipher", "certificate", "https", "encryption" },
            var k when k.Contains("注入") => new[] { "injection", "sql", "xss", "command injection", "ldap", "xpath" },
            var k when k.Contains("不安全设计") => new[] { "insecure design", "business logic", "race condition" },
            var k when k.Contains("安全配置") => new[] { "misconfiguration", "default", "directory listing", "error message", "debug" },
            var k when k.Contains("缺陷和过时") => new[] { "outdated", "vulnerable component", "cve-", "end of life" },
            var k when k.Contains("身份识别") => new[] { "authentication", "session", "password", "brute force", "credential" },
            var k when k.Contains("完整性") => new[] { "integrity", "deserialization", "ci/cd", "supply chain" },
            var k when k.Contains("日志") => new[] { "logging", "monitoring", "audit", "detection" },
            var k when k.Contains("请求伪造") => new[] { "ssrf", "server-side request" },
            _ => Array.Empty<string>()
        };

        return ContainsKeyword(vuln, keywords);
    }

    private Dictionary<string, List<UnifiedVulnerability>> CategorizeWebVulns(List<UnifiedVulnerability> webVulns)
    {
        var categories = new Dictionary<string, List<UnifiedVulnerability>>();

        foreach (var vuln in webVulns)
        {
            var category = DetermineWebVulnCategory(vuln);
            if (!categories.ContainsKey(category))
                categories[category] = new List<UnifiedVulnerability>();
            categories[category].Add(vuln);
        }

        return categories;
    }

    private string DetermineWebVulnCategory(UnifiedVulnerability vuln)
    {
        if (ContainsKeyword(vuln, "sql injection", "sql注入"))
            return "SQL注入";
        if (ContainsKeyword(vuln, "xss", "cross-site scripting", "跨站脚本"))
            return "跨站脚本(XSS)";
        if (ContainsKeyword(vuln, "csrf", "cross-site request forgery"))
            return "跨站请求伪造(CSRF)";
        if (ContainsKeyword(vuln, "file upload", "文件上传"))
            return "文件上传漏洞";
        if (ContainsKeyword(vuln, "file inclusion", "lfi", "rfi", "path traversal", "目录遍历"))
            return "路径遍历/文件包含";
        if (ContainsKeyword(vuln, "ssrf", "server-side request"))
            return "服务端请求伪造(SSRF)";
        if (ContainsKeyword(vuln, "authentication", "login", "password", "session", "认证"))
            return "认证与会话管理";
        if (ContainsKeyword(vuln, "information disclosure", "信息泄露", "sensitive data"))
            return "信息泄露";
        if (ContainsKeyword(vuln, "command injection", "code execution", "命令注入"))
            return "命令注入/代码执行";
        if (ContainsKeyword(vuln, "deserialization", "反序列化"))
            return "反序列化漏洞";

        return "其他Web漏洞";
    }

    private string GetWebVulnFixGuide(string category, List<UnifiedVulnerability> vulns)
    {
        var guide = category switch
        {
            "SQL注入" => @"修复方案：
1. 所有数据库查询使用参数化查询（PreparedStatement）
2. 禁止拼接SQL语句
3. 对输入数据进行类型校验和白名单过滤
4. 使用ORM框架减少手写SQL
5. 配置数据库账户最小权限原则
6. 启用WAF的SQL注入防护规则
7. 对错误信息进行统一处理，避免暴露数据库信息",

            "跨站脚本(XSS)" => @"修复方案：
1. 对所有用户输入进行HTML实体编码输出
2. 使用Content-Security-Policy(CSP)头限制脚本执行
3. 对不同上下文（HTML/JS/URL/CSS）使用对应的编码方式
4. 使用安全的模板引擎（自动转义）
5. 设置Cookie的HttpOnly和Secure属性
6. 对富文本内容使用白名单过滤
7. 启用X-XSS-Protection响应头",

            "跨站请求伪造(CSRF)" => @"修复方案：
1. 所有状态变更请求添加CSRF Token验证
2. 验证Referer/Origin头
3. 对敏感操作增加二次确认
4. 使用SameSite Cookie属性
5. 避免使用GET请求执行状态变更操作",

            "文件上传漏洞" => @"修复方案：
1. 严格校验文件类型（基于文件内容而非扩展名）
2. 限制上传文件大小
3. 重命名上传文件（使用随机文件名）
4. 上传目录禁止脚本执行权限
5. 将上传文件存储在Web根目录之外
6. 使用病毒扫描检查上传文件
7. 配置独立的文件服务域名",

            "路径遍历/文件包含" => @"修复方案：
1. 对文件路径参数进行严格白名单校验
2. 使用chroot或容器限制文件访问范围
3. 禁止用户输入直接拼接文件路径
4. 过滤../、..\等路径穿越字符
5. 使用文件ID映射代替直接路径引用
6. 配置Web服务器禁止访问敏感目录",

            "服务端请求伪造(SSRF)" => @"修复方案：
1. 对URL参数进行严格白名单校验
2. 禁止访问内网IP地址段（10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16）
3. 禁止访问本地回环地址和元数据服务地址
4. 使用DNS解析结果校验（防止DNS重绑定）
5. 限制出站请求的协议（仅允许HTTP/HTTPS）
6. 配置网络层出站白名单",

            "认证与会话管理" => @"修复方案：
1. 实施强密码策略（长度、复杂度要求）
2. 启用多因素认证(MFA)
3. 配置账户锁定策略（防暴力破解）
4. 使用安全的会话管理（随机SessionID、定期轮换）
5. 登录后重新生成SessionID
6. 设置合理的会话超时时间
7. 敏感操作要求重新认证
8. 记录并监控异常登录行为",

            "信息泄露" => @"修复方案：
1. 移除生产环境的调试信息和错误详情
2. 配置统一的错误处理页面
3. 移除不必要的HTTP响应头（Server, X-Powered-By等）
4. 禁用目录列表功能
5. 移除备份文件、测试文件和注释中的敏感信息
6. 配置robots.txt但不依赖其作为安全措施
7. 对API响应进行数据脱敏",

            "命令注入/代码执行" => @"修复方案：
1. 避免调用系统命令，使用语言内置库替代
2. 如必须调用外部命令，使用参数数组而非字符串拼接
3. 对输入进行严格白名单校验
4. 使用沙箱环境执行不可信代码
5. 配置最小权限运行应用程序
6. 禁用危险函数（eval, exec, system等）",

            "反序列化漏洞" => @"修复方案：
1. 避免反序列化不可信数据
2. 使用安全的序列化格式（JSON代替Java原生序列化）
3. 配置反序列化白名单（限制可反序列化的类）
4. 对序列化数据进行完整性校验（签名/HMAC）
5. 升级相关框架到修复版本
6. 使用运行时应用自我保护(RASP)检测",

            _ => @"修复方案：
1. 确认漏洞详情和影响范围
2. 参考漏洞对应的CVE/CWE修复建议
3. 在测试环境验证修复方案
4. 部署修复并进行复测验证"
        };

        var sb = new StringBuilder(guide);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("受影响的URL/组件：");
        foreach (var vuln in vulns.Take(20))
        {
            sb.AppendLine($"  - [{vuln.SeverityDisplay}] {vuln.AffectedComponent ?? vuln.AffectedTarget}: {vuln.Title}");
        }
        if (vulns.Count > 20)
        {
            sb.AppendLine($"  ... 及其他 {vulns.Count - 20} 个");
        }

        return sb.ToString();
    }

    #endregion

    #region 报告导出

    /// <summary>
    /// 导出为HTML报告
    /// </summary>
    public async Task<string> ExportToHtmlAsync(SecurityTestReport report, string outputPath)
    {
        var html = GenerateHtmlReport(report);
        await File.WriteAllTextAsync(outputPath, html, Encoding.UTF8);
        return outputPath;
    }

    /// <summary>
    /// 导出为Markdown报告
    /// </summary>
    public async Task<string> ExportToMarkdownAsync(SecurityTestReport report, string outputPath)
    {
        var md = GenerateMarkdownReport(report);
        await File.WriteAllTextAsync(outputPath, md, Encoding.UTF8);
        return outputPath;
    }

    /// <summary>
    /// 导出为JSON格式
    /// </summary>
    public async Task<string> ExportToJsonAsync(SecurityTestReport report, string outputPath)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        await File.WriteAllTextAsync(outputPath, json, Encoding.UTF8);
        return outputPath;
    }

    private string GenerateHtmlReport(SecurityTestReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"UTF-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\">");
        sb.AppendLine($"<title>安全测试报告 - {report.ProjectName}</title>");
        sb.AppendLine("<style>");
        sb.AppendLine(GetReportCss());
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        // 封面
        sb.AppendLine("<div class=\"cover\">");
        sb.AppendLine("<h1>安全测试报告</h1>");
        sb.AppendLine($"<h2>{report.ProjectName} {report.ProjectVersion}</h2>");
        sb.AppendLine($"<p>报告编号: {report.ReportId}</p>");
        sb.AppendLine($"<p>生成时间: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss}</p>");
        sb.AppendLine($"<p>测试人员: {report.TestedBy}</p>");
        sb.AppendLine("</div>");

        // 概述
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>一、测试概述</h2>");
        sb.AppendLine($"<pre class=\"summary\">{report.ExecutiveSummary}</pre>");
        sb.AppendLine("</div>");

        // 风险评分
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>二、风险评估</h2>");
        sb.AppendLine("<div class=\"risk-score\">");
        sb.AppendLine($"<div class=\"score\" style=\"color:{report.RiskLevelColor}\">{report.RiskScore:F0}</div>");
        sb.AppendLine($"<div class=\"level\" style=\"color:{report.RiskLevelColor}\">{report.RiskLevel}</div>");
        sb.AppendLine("</div>");
        sb.AppendLine("<div class=\"vuln-stats\">");
        sb.AppendLine($"<span class=\"stat critical\">严重: {report.CriticalCount}</span>");
        sb.AppendLine($"<span class=\"stat high\">高危: {report.HighCount}</span>");
        sb.AppendLine($"<span class=\"stat medium\">中危: {report.MediumCount}</span>");
        sb.AppendLine($"<span class=\"stat low\">低危: {report.LowCount}</span>");
        sb.AppendLine($"<span class=\"stat info\">信息: {report.InfoCount}</span>");
        sb.AppendLine("</div>");
        sb.AppendLine("</div>");

        // 关键发现
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>三、关键发现</h2>");
        sb.AppendLine("<ul>");
        foreach (var finding in report.KeyFindings)
        {
            sb.AppendLine($"<li>{finding}</li>");
        }
        sb.AppendLine("</ul>");
        sb.AppendLine("</div>");

        // 紧急处理事项
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>四、紧急处理事项</h2>");
        sb.AppendLine("<ol>");
        foreach (var action in report.ImmediateActions)
        {
            sb.AppendLine($"<li>{action}</li>");
        }
        sb.AppendLine("</ol>");
        sb.AppendLine("</div>");

        // 工具扫描摘要
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>五、扫描工具执行情况</h2>");
        sb.AppendLine("<table class=\"tool-table\">");
        sb.AppendLine("<tr><th>工具</th><th>类别</th><th>目标</th><th>耗时</th><th>发现数</th><th>状态</th></tr>");
        foreach (var tool in report.ToolSummaries)
        {
            sb.AppendLine($"<tr><td>{tool.ToolName}</td><td>{tool.ToolCategory}</td><td>{tool.TargetScanned}</td>");
            sb.AppendLine($"<td>{tool.DurationDisplay}</td><td>{tool.TotalFindings}</td><td>{tool.StatusDisplay}</td></tr>");
        }
        sb.AppendLine("</table>");
        sb.AppendLine("</div>");

        // 漏洞详情
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>六、漏洞详情</h2>");
        foreach (var vuln in report.Vulnerabilities)
        {
            sb.AppendLine($"<div class=\"vuln-card severity-{vuln.Severity.ToString().ToLower()}\">");
            sb.AppendLine($"<div class=\"vuln-header\">");
            sb.AppendLine($"<span class=\"vuln-id\">{vuln.Id}</span>");
            sb.AppendLine($"<span class=\"vuln-severity\">{vuln.SeverityDisplay}</span>");
            sb.AppendLine($"<span class=\"vuln-title\">{vuln.Title}</span>");
            sb.AppendLine("</div>");
            sb.AppendLine($"<p><strong>目标:</strong> {vuln.AffectedTarget}</p>");
            if (!string.IsNullOrEmpty(vuln.AffectedComponent))
                sb.AppendLine($"<p><strong>组件:</strong> {vuln.AffectedComponent}</p>");
            if (!string.IsNullOrEmpty(vuln.CveId))
                sb.AppendLine($"<p><strong>CVE:</strong> {vuln.CveId} (CVSS: {vuln.CvssScore:F1})</p>");
            sb.AppendLine($"<p><strong>描述:</strong> {vuln.Description}</p>");
            sb.AppendLine($"<p><strong>来源:</strong> {vuln.SourceTool} ({vuln.SourceCategory})</p>");
            if (!string.IsNullOrEmpty(vuln.Remediation))
                sb.AppendLine($"<p><strong>修复建议:</strong> {vuln.Remediation}</p>");
            sb.AppendLine("</div>");
        }
        sb.AppendLine("</div>");

        // 修复建议
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>七、修复建议</h2>");
        foreach (var rem in report.Remediations)
        {
            sb.AppendLine($"<div class=\"remediation-card\">");
            sb.AppendLine($"<h3>[{rem.PriorityDisplay}] {rem.Title}</h3>");
            sb.AppendLine($"<p><strong>类别:</strong> {rem.Category} | <strong>影响数:</strong> {rem.AffectedCount} | <strong>预估工时:</strong> {rem.EffortDisplay}</p>");
            sb.AppendLine($"<p>{rem.Description}</p>");
            sb.AppendLine($"<pre>{rem.DetailedSteps}</pre>");
            sb.AppendLine("</div>");
        }
        sb.AppendLine("</div>");

        // 合规性检查
        sb.AppendLine("<div class=\"section\">");
        sb.AppendLine("<h2>八、合规性检查</h2>");
        var complianceGroups = report.ComplianceResults.GroupBy(c => c.Standard);
        foreach (var group in complianceGroups)
        {
            sb.AppendLine($"<h3>{group.Key}</h3>");
            sb.AppendLine("<table class=\"compliance-table\">");
            sb.AppendLine("<tr><th>检查项</th><th>结果</th><th>说明</th></tr>");
            foreach (var check in group)
            {
                var statusClass = check.IsPassed ? "pass" : "fail";
                var statusText = check.IsPassed ? "✓ 通过" : "✗ 不通过";
                sb.AppendLine($"<tr class=\"{statusClass}\"><td>{check.CheckItem}</td><td>{statusText}</td><td>{check.Details}</td></tr>");
            }
            sb.AppendLine("</table>");
        }
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"footer\">");
        sb.AppendLine($"<p>报告生成时间: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss} | 报告编号: {report.ReportId}</p>");
        sb.AppendLine("<p>本报告仅供内部安全评估使用，请妥善保管。</p>");
        sb.AppendLine("</div>");

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");

        return sb.ToString();
    }

    private string GenerateMarkdownReport(SecurityTestReport report)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"# 安全测试报告 - {report.ProjectName}");
        sb.AppendLine();
        sb.AppendLine($"- **报告编号**: {report.ReportId}");
        sb.AppendLine($"- **项目版本**: {report.ProjectVersion}");
        sb.AppendLine($"- **测试环境**: {report.TargetEnvironment}");
        sb.AppendLine($"- **测试人员**: {report.TestedBy}");
        sb.AppendLine($"- **测试时间**: {report.TestStartTime:yyyy-MM-dd} ~ {report.TestEndTime:yyyy-MM-dd}");
        sb.AppendLine($"- **生成时间**: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();

        sb.AppendLine("## 一、测试概述");
        sb.AppendLine();
        sb.AppendLine(report.ExecutiveSummary);
        sb.AppendLine();

        sb.AppendLine("## 二、风险评估");
        sb.AppendLine();
        sb.AppendLine($"**综合风险评分: {report.RiskScore:F0}/100 ({report.RiskLevel})**");
        sb.AppendLine();
        sb.AppendLine("| 严重程度 | 数量 |");
        sb.AppendLine("|---------|------|");
        sb.AppendLine($"| 🔴 严重 | {report.CriticalCount} |");
        sb.AppendLine($"| 🟠 高危 | {report.HighCount} |");
        sb.AppendLine($"| 🟡 中危 | {report.MediumCount} |");
        sb.AppendLine($"| 🔵 低危 | {report.LowCount} |");
        sb.AppendLine($"| ⚪ 信息 | {report.InfoCount} |");
        sb.AppendLine($"| **合计** | **{report.TotalVulnerabilities}** |");
        sb.AppendLine();

        sb.AppendLine("## 三、关键发现");
        sb.AppendLine();
        foreach (var finding in report.KeyFindings)
        {
            sb.AppendLine($"- {finding}");
        }
        sb.AppendLine();

        sb.AppendLine("## 四、紧急处理事项");
        sb.AppendLine();
        for (int i = 0; i < report.ImmediateActions.Count; i++)
        {
            sb.AppendLine($"{i + 1}. {report.ImmediateActions[i]}");
        }
        sb.AppendLine();

        sb.AppendLine("## 五、扫描工具执行情况");
        sb.AppendLine();
        sb.AppendLine("| 工具 | 类别 | 目标 | 耗时 | 发现数 | 状态 |");
        sb.AppendLine("|------|------|------|------|--------|------|");
        foreach (var tool in report.ToolSummaries)
        {
            sb.AppendLine($"| {tool.ToolName} | {tool.ToolCategory} | {tool.TargetScanned} | {tool.DurationDisplay} | {tool.TotalFindings} | {tool.StatusDisplay} |");
        }
        sb.AppendLine();

        sb.AppendLine("## 六、漏洞详情");
        sb.AppendLine();
        var severityGroups = report.Vulnerabilities.GroupBy(v => v.Severity).OrderByDescending(g => g.Key);
        foreach (var group in severityGroups)
        {
            sb.AppendLine($"### {group.First().SeverityDisplay}漏洞 ({group.Count()}个)");
            sb.AppendLine();
            foreach (var vuln in group)
            {
                sb.AppendLine($"#### [{vuln.Id}] {vuln.Title}");
                sb.AppendLine();
                sb.AppendLine($"- **严重程度**: {vuln.SeverityDisplay}");
                sb.AppendLine($"- **目标**: {vuln.AffectedTarget}");
                if (!string.IsNullOrEmpty(vuln.AffectedComponent))
                    sb.AppendLine($"- **组件**: {vuln.AffectedComponent}");
                if (!string.IsNullOrEmpty(vuln.CveId))
                    sb.AppendLine($"- **CVE**: {vuln.CveId} (CVSS: {vuln.CvssScore:F1})");
                sb.AppendLine($"- **来源工具**: {vuln.SourceTool}");
                sb.AppendLine($"- **描述**: {vuln.Description}");
                if (!string.IsNullOrEmpty(vuln.Remediation))
                    sb.AppendLine($"- **修复建议**: {vuln.Remediation}");
                sb.AppendLine();
            }
        }

        sb.AppendLine("## 七、修复建议");
        sb.AppendLine();
        foreach (var rem in report.Remediations)
        {
            sb.AppendLine($"### [{rem.PriorityDisplay}] {rem.Title}");
            sb.AppendLine();
            sb.AppendLine($"- **类别**: {rem.Category}");
            sb.AppendLine($"- **影响数量**: {rem.AffectedCount}");
            sb.AppendLine($"- **预估工时**: {rem.EffortDisplay}");
            sb.AppendLine($"- **负责人**: {rem.Responsible}");
            sb.AppendLine();
            sb.AppendLine(rem.Description);
            sb.AppendLine();
            sb.AppendLine("```");
            sb.AppendLine(rem.DetailedSteps);
            sb.AppendLine("```");
            sb.AppendLine();
        }

        sb.AppendLine("## 八、合规性检查");
        sb.AppendLine();
        var mdComplianceGroups = report.ComplianceResults.GroupBy(c => c.Standard);
        foreach (var group in mdComplianceGroups)
        {
            sb.AppendLine($"### {group.Key}");
            sb.AppendLine();
            sb.AppendLine("| 检查项 | 结果 | 说明 |");
            sb.AppendLine("|--------|------|------|");
            foreach (var check in group)
            {
                var status = check.IsPassed ? "✅ 通过" : "❌ 不通过";
                sb.AppendLine($"| {check.CheckItem} | {status} | {check.Details} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine($"*报告生成时间: {report.GeneratedAt:yyyy-MM-dd HH:mm:ss} | 报告编号: {report.ReportId}*");
        sb.AppendLine();
        sb.AppendLine("*本报告仅供内部安全评估使用，请妥善保管。*");

        return sb.ToString();
    }

    private string GetReportCss()
    {
        return @"
body { font-family: 'Microsoft YaHei', sans-serif; margin: 0; padding: 20px; background: #1e1e2e; color: #cdd6f4; }
.cover { text-align: center; padding: 60px 20px; border-bottom: 2px solid #45475a; margin-bottom: 30px; }
.cover h1 { font-size: 2.5em; color: #89b4fa; margin-bottom: 10px; }
.cover h2 { font-size: 1.5em; color: #a6adc8; }
.section { margin-bottom: 40px; padding: 20px; background: #313244; border-radius: 8px; }
.section h2 { color: #89b4fa; border-bottom: 1px solid #45475a; padding-bottom: 10px; }
.section h3 { color: #cba6f7; }
.risk-score { text-align: center; padding: 20px; }
.risk-score .score { font-size: 4em; font-weight: bold; }
.risk-score .level { font-size: 1.5em; }
.vuln-stats { display: flex; justify-content: center; gap: 20px; margin-top: 20px; flex-wrap: wrap; }
.stat { padding: 8px 16px; border-radius: 4px; font-weight: bold; }
.stat.critical { background: #f38ba8; color: #1e1e2e; }
.stat.high { background: #fab387; color: #1e1e2e; }
.stat.medium { background: #f9e2af; color: #1e1e2e; }
.stat.low { background: #89b4fa; color: #1e1e2e; }
.stat.info { background: #a6adc8; color: #1e1e2e; }
table { width: 100%; border-collapse: collapse; margin: 10px 0; }
th, td { padding: 10px; text-align: left; border: 1px solid #45475a; }
th { background: #45475a; color: #cdd6f4; }
.tool-table td, .compliance-table td { font-size: 0.9em; }
.compliance-table .pass td:nth-child(2) { color: #a6e3a1; }
.compliance-table .fail td:nth-child(2) { color: #f38ba8; }
.vuln-card { margin: 15px 0; padding: 15px; border-radius: 6px; border-left: 4px solid; }
.vuln-card.severity-critical { border-color: #f38ba8; background: rgba(243,139,168,0.1); }
.vuln-card.severity-high { border-color: #fab387; background: rgba(250,179,135,0.1); }
.vuln-card.severity-medium { border-color: #f9e2af; background: rgba(249,226,175,0.1); }
.vuln-card.severity-low { border-color: #89b4fa; background: rgba(137,180,250,0.1); }
.vuln-card.severity-info { border-color: #a6adc8; background: rgba(166,173,200,0.1); }
.vuln-header { display: flex; align-items: center; gap: 10px; margin-bottom: 10px; }
.vuln-id { font-family: monospace; background: #45475a; padding: 2px 8px; border-radius: 3px; font-size: 0.85em; }
.vuln-severity { font-weight: bold; font-size: 0.85em; }
.vuln-title { font-weight: bold; }
.remediation-card { margin: 15px 0; padding: 15px; background: #1e1e2e; border-radius: 6px; border: 1px solid #45475a; }
.remediation-card h3 { color: #f9e2af; margin-top: 0; }
.remediation-card pre { background: #181825; padding: 12px; border-radius: 4px; overflow-x: auto; font-size: 0.9em; white-space: pre-wrap; }
pre.summary { background: #1e1e2e; padding: 15px; border-radius: 4px; white-space: pre-wrap; line-height: 1.6; }
ul, ol { line-height: 1.8; }
.footer { text-align: center; padding: 20px; color: #6c7086; border-top: 1px solid #45475a; margin-top: 40px; }
@media print { body { background: white; color: black; } .section { background: #f8f8f8; } }
";
    }

    #endregion
    #region 报告持久化（2026-11-05）

    /// <summary>
    /// 报告落盘目录。此前所有报告都只活在 ViewModel 内存里，关掉软件就没了 ——
    /// 这份数据（扫描耗时、漏洞清单、评分）恰恰是事后要复查的东西，必须持久化。
    /// </summary>
    public string ReportsDirectory =>
        Path.Combine(Core.Services.DataRoot.Resolve(), "SecurityReports");

    private string IndexPath => Path.Combine(ReportsDirectory, "index.json");

    /// <summary>保存报告（JSON）+ 更新索引；返回 JSON 路径。失败抛异常由调用方提示。</summary>
    public string SaveReport(SecurityTestReport report, string? htmlPath = null)
    {
        Directory.CreateDirectory(ReportsDirectory);

        var jsonPath = Path.Combine(ReportsDirectory, report.ReportId + ".json");
        File.WriteAllText(jsonPath,
            Newtonsoft.Json.JsonConvert.SerializeObject(report, Newtonsoft.Json.Formatting.Indented));

        var index = LoadReportIndex();
        index.RemoveAll(x => x.ReportId == report.ReportId);
        index.Add(new SecurityReportIndexItem
        {
            ReportId = report.ReportId,
            ProjectName = report.ProjectName,
            ProjectVersion = report.ProjectVersion,
            TargetEnvironment = report.TargetEnvironment,
            TestedBy = report.TestedBy,
            GeneratedAt = report.GeneratedAt,
            Total = report.TotalVulnerabilities,
            Critical = report.CriticalCount,
            High = report.HighCount,
            Medium = report.MediumCount,
            Low = report.LowCount,
            JsonPath = jsonPath,
            HtmlPath = htmlPath ?? "",
        });

        WriteIndex(index);
        return jsonPath;
    }

    /// <summary>读索引（按时间倒序）。索引损坏时返回空表而不是抛异常——不能让一份坏文件挡住整个页面。</summary>
    public List<SecurityReportIndexItem> LoadReportIndex()
    {
        try
        {
            if (!File.Exists(IndexPath)) return new List<SecurityReportIndexItem>();

            var json = File.ReadAllText(IndexPath);
            var list = Newtonsoft.Json.JsonConvert.DeserializeObject<List<SecurityReportIndexItem>>(json)
                       ?? new List<SecurityReportIndexItem>();

            return list.OrderByDescending(x => x.GeneratedAt).ToList();
        }
        catch
        {
            return new List<SecurityReportIndexItem>();
        }
    }

    private void WriteIndex(List<SecurityReportIndexItem> index)
        => File.WriteAllText(IndexPath,
            Newtonsoft.Json.JsonConvert.SerializeObject(index, Newtonsoft.Json.Formatting.Indented));

    /// <summary>按 id 读完整报告；不存在或损坏返回 null。</summary>
    public SecurityTestReport? LoadReport(string reportId)
    {
        try
        {
            var path = Path.Combine(ReportsDirectory, reportId + ".json");
            if (!File.Exists(path)) return null;
            return Newtonsoft.Json.JsonConvert.DeserializeObject<SecurityTestReport>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>删除报告（JSON + 索引项；HTML 是用户导出的文件，不动）。</summary>
    public void DeleteReport(string reportId)
    {
        try
        {
            var path = Path.Combine(ReportsDirectory, reportId + ".json");
            if (File.Exists(path)) File.Delete(path);

            var index = LoadReportIndex();
            index.RemoveAll(x => x.ReportId == reportId);
            WriteIndex(index);
        }
        catch { /* 删除失败不影响已展示的列表 */ }
    }

    #endregion

}

#region 输入模型

public class SecurityReportInput
{
    public string ProjectName { get; set; }
    public string ProjectVersion { get; set; }
    public string TargetEnvironment { get; set; }
    public string TestedBy { get; set; }
    public DateTime TestStartTime { get; set; }
    public DateTime TestEndTime { get; set; }
    public string TestScope { get; set; }

    // GVM
    public List<GvmVulnerability> GvmResults { get; set; }
    public string GvmTarget { get; set; }
    public (DateTime Start, DateTime End)? GvmScanTime { get; set; }

    // AWVS
    public List<AwvsVulnerability> AwvsResults { get; set; }
    public string AwvsTarget { get; set; }
    public (DateTime Start, DateTime End)? AwvsScanTime { get; set; }

    // AppScan
    public List<ScanIssue> AppScanResults { get; set; }
    public string AppScanTarget { get; set; }
    public (DateTime Start, DateTime End)? AppScanScanTime { get; set; }

    // ClamAV
    public List<ClamAvThreat> ClamAvResults { get; set; }
    public string ClamAvTarget { get; set; }
    public (DateTime Start, DateTime End)? ClamAvScanTime { get; set; }

    // Nmap
    public List<NmapHostResult> NmapResults { get; set; }
    public string NmapTarget { get; set; }
    public (DateTime Start, DateTime End)? NmapScanTime { get; set; }

    // Nuclei
    public List<NucleiResult> NucleiResults { get; set; }
    public string NucleiTarget { get; set; }
    public (DateTime Start, DateTime End)? NucleiScanTime { get; set; }

    // 火绒
    public List<HuorongThreat> HuorongResults { get; set; }
    public string HuorongTarget { get; set; }
    public (DateTime Start, DateTime End)? HuorongScanTime { get; set; }
}

#endregion

#region 各工具结果模型

public class GvmVulnerability
{
    public string Name { get; set; }
    public string Description { get; set; }

    /// <summary>
    /// GVM 自带的严重度（2026-11-05 补）。此前这个模型只有 CVSS，
    /// 上游一转手严重度就丢了，导入时只能靠 CVSS 猜——CVSS 缺失时 High/Critical 会变成 Info。
    /// </summary>
    public GvmSeverity Severity { get; set; } = GvmSeverity.None;

    public double CvssScore { get; set; }
    public string CveId { get; set; }
    public string AffectedComponent { get; set; }
    public int? Port { get; set; }
    public string Protocol { get; set; }
    public string Evidence { get; set; }
    public string Solution { get; set; }
    public List<string> References { get; set; }
}

public class ClamAvThreat
{
    public string FilePath { get; set; }
    public string MalwareName { get; set; }
    public string SignatureName { get; set; }
    public long FileSize { get; set; }
    public string FileHash { get; set; }
}

public class NmapHostResult
{
    public string IpAddress { get; set; }
    public string Hostname { get; set; }
    public string OsGuess { get; set; }
    public List<NmapPort> OpenPorts { get; set; }
    public List<NmapScriptResult> ScriptResults { get; set; }
}

public class NucleiResult
{
    public string TemplateId { get; set; }
    public string TemplateName { get; set; }
    public string Description { get; set; }
    public string Severity { get; set; }
    public string CveId { get; set; }
    public string CweId { get; set; }
    public double CvssScore { get; set; }
    public string MatchedUrl { get; set; }
    public string MatchedContent { get; set; }
    public string ExtractedResults { get; set; }
    public string Remediation { get; set; }
    public List<string> References { get; set; }
    public List<string> Tags { get; set; }
}



#endregion


/// 安全报告服务使用示例
public class SecurityReportUsageExample
{
    private readonly SecurityReportService _reportService = new();

    /// <summary>
    /// 完整使用示例：汇总所有工具结果并生成报告
    /// </summary>
    public async Task GenerateFullReportExample()
    {
        var input = new SecurityReportInput
        {
            ProjectName = "XX管理系统",
            ProjectVersion = "v2.1.0",
            TargetEnvironment = "预生产环境",
            TestedBy = "安全测试团队",
            TestStartTime = DateTime.Now.AddDays(-3),
            TestEndTime = DateTime.Now,
            TestScope = "Web应用、主机系统、网络层",

            // GVM扫描结果
            GvmTarget = "192.168.1.0/24",
            GvmScanTime = (DateTime.Now.AddHours(-8), DateTime.Now.AddHours(-4)),
            GvmResults = new List<GvmVulnerability>
                {
                    new()
                    {
                        Name = "Apache HTTP Server 路径遍历漏洞",
                        Description = "Apache HTTP Server 2.4.49 存在路径遍历漏洞，攻击者可读取服务器任意文件",
                        CvssScore = 9.8,
                        CveId = "CVE-2021-41773",
                        AffectedComponent = "Apache/2.4.49",
                        Port = 80,
                        Protocol = "tcp",
                        Solution = "升级Apache HTTP Server到2.4.51或更高版本",
                        References = new List<string> { "https://httpd.apache.org/security/vulnerabilities_24.html" }
                    }
                },

            // AWVS扫描结果
            AwvsTarget = "https://app.example.com",
            AwvsScanTime = (DateTime.Now.AddHours(-6), DateTime.Now.AddHours(-3)),
            AwvsResults = new List<AwvsVulnerability>
                {
                    new()
                    {
                        VulnName = "SQL Injection",
                        Description = "在登录接口发现SQL注入漏洞",
                        Severity = AwvsSeverity.High,
                        CweId = "CWE-89",
                        CvssScore = 8.6,
                        AffectedUrl = "https://app.example.com/api/login",
                        Request = "POST /api/login HTTP/1.1\nusername=admin' OR 1=1--",
                        Recommendation = "使用参数化查询，对输入进行严格校验"
                    }
                },

            // Nmap扫描结果
            NmapTarget = "192.168.1.100",
            NmapScanTime = (DateTime.Now.AddHours(-10), DateTime.Now.AddHours(-9)),
            NmapResults = new List<NmapHostResult>
                {
                    new()
                    {
                        IpAddress = "192.168.1.100",
                        Hostname = "web-server-01",
                        OsGuess = "Linux 5.x",
                        OpenPorts = new List<NmapPort>
                        {
                            new() { PortNumber = 22, Protocol = "tcp", ServiceName = "ssh", ServiceVersion = "OpenSSH 7.4" },
                            new() { PortNumber = 80, Protocol = "tcp", ServiceName = "http", ServiceVersion = "Apache 2.4.49" },
                            new() { PortNumber = 3306, Protocol = "tcp", ServiceName = "mysql", ServiceVersion = "MySQL 5.6.51" },
                            new() { PortNumber = 6379, Protocol = "tcp", ServiceName = "redis", ServiceVersion = "Redis 5.0.7" }
                        },
                        ScriptResults = new List<NmapScriptResult>
                        {
                            new()
                            {
                                ScriptId = "redis-info",
                                Output = "Redis未设置密码认证",
                                IsVulnerable = true,
                                VulnName = "Redis未授权访问",
                                RiskLevel = "high",
                                Port = 6379,
                                Remediation = "配置Redis密码认证，绑定内网IP，禁止外网访问"
                            }
                        }
                    }
                },

            // Nuclei扫描结果
            NucleiTarget = "https://app.example.com",
            NucleiScanTime = (DateTime.Now.AddHours(-5), DateTime.Now.AddHours(-2)),
            NucleiResults = new List<NucleiResult>
                {
                    new()
                    {
                        TemplateId = "CVE-2021-44228",
                        TemplateName = "Apache Log4j RCE (Log4Shell)",
                        Description = "检测到Log4j远程代码执行漏洞",
                        Severity = "critical",
                        CveId = "CVE-2021-44228",
                        CvssScore = 10.0,
                        MatchedUrl = "https://app.example.com/api/search",
                        MatchedContent = "JNDI lookup triggered",
                        Remediation = "升级Log4j到2.17.1或更高版本，或移除JndiLookup类",
                        References = new List<string> { "https://logging.apache.org/log4j/2.x/security.html" },
                        Tags = new List<string> { "cve", "rce", "log4j", "critical" }
                    }
                },

            // ClamAV扫描结果
            ClamAvTarget = "192.168.1.100:/opt/uploads",
            ClamAvScanTime = (DateTime.Now.AddHours(-4), DateTime.Now.AddHours(-3)),
            ClamAvResults = new List<ClamAvThreat>
                {
                    new()
                    {
                        FilePath = "/opt/uploads/2024/shell.php",
                        MalwareName = "Php.Webshell.Generic-1",
                        SignatureName = "Php.Webshell.Generic",
                        FileSize = 2048,
                        FileHash = "a1b2c3d4e5f6..."
                    }
                },

            // 火绒扫描结果
            HuorongTarget = "WORKSTATION-01",
            HuorongScanTime = (DateTime.Now.AddHours(-3), DateTime.Now.AddHours(-1)),
            HuorongResults = new List<HuorongThreat>
                {
                    new()
                    {
                        FilePath = @"C:\Users\admin\Downloads\crack.exe",
                        FileName = "crack.exe",
                        ThreatName = "Trojan/Generic.ASMalwS",
                        ThreatType = ThreatType.Trojan.ToString(),
                        DetectionMethod = "特征匹配",
                        FileHash = "e5f6a7b8c9d0...",
                        FileSize = 524288,
                        DetectedAt = DateTime.Now.AddHours(-2),
                        Severity = ThreatSeverity.High
                    }
                }
        };

        // 生成报告
        var report = _reportService.GenerateReport(input);

        // 导出为多种格式
        var basePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "SecurityReports");
        Directory.CreateDirectory(basePath);

        var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        await _reportService.ExportToHtmlAsync(report, Path.Combine(basePath, $"安全测试报告_{timestamp}.html"));
        await _reportService.ExportToMarkdownAsync(report, Path.Combine(basePath, $"安全测试报告_{timestamp}.md"));
        await _reportService.ExportToJsonAsync(report, Path.Combine(basePath, $"安全测试报告_{timestamp}.json"));
    }



}
