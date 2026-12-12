using Core.Interfaces;
using Core.Models;
using System.ComponentModel;
using System.Text;
using Tools.Services;

namespace Agent.Tools;

public static class WeComTools
{
    private static WeChatService _weComService;

    /// <summary>
    /// 初始化工具，传入企业微信配置
    /// </summary>
    public static void Init(IStorageService storageService)
    {
        _weComService = new WeChatService(storageService);
    }

    [Description("根据姓名搜索企业成员。支持模糊匹配。如果找到多个同名用户，会返回他们的部门信息供进一步确认。返回结果包含 userid 和 部门ID。")]
    public static async Task<string> SearchUser(string name)
    {
        try
        {
            var allUsers = await _weComService.GetAllUsersAsync();

            // 过滤匹配的用户 (包含姓名或 userid 匹配)
            var matchedUsers = allUsers.Where(u =>
                u.name.Contains(name) ||
                u.userid.Equals(name, StringComparison.OrdinalIgnoreCase)
            ).ToList();

            if (!matchedUsers.Any())
            {
                return $"未找到姓名包含 '{name}' 的成员。";
            }

            if (matchedUsers.Count > 1)
            {
                var sb = new StringBuilder($"找到 {matchedUsers.Count} 位匹配的成员，请确认具体是哪一位：\n");
                foreach (var u in matchedUsers)
                {
                    string depts = string.Join(",", u.department);
                    sb.AppendLine($"- 姓名: {u.name}, 账号(userid): {u.userid}, 部门ID: {depts}, 职位: {u.position ?? "无"}");
                }
                return sb.ToString();
            }
            else
            {
                var u = matchedUsers.First();
                return $"找到成员：姓名: {u.name}, 账号(userid): {u.userid}, 部门ID: {string.Join(",", u.department)}";
            }
        }
        catch (Exception ex)
        {
            return $"搜索过程中出现错误: {ex.Message}";
        }
    }

    [Description("获取公司的部门架构列表。如果不提供parentId，则获取全量部门。用于了解公司结构或查找特定部门的ID。")]
    public static async Task<string> GetDepartmentStructure(int? parentId = null)
    {
        try
        {
            var res = await _weComService.GetDepartmentsimplelist(parentId);
            if (res.ErrCode != 0) return $"获取部门失败: {res.ErrMsg}";

            var sb = new StringBuilder("公司部门列表：\n");
            foreach (var dept in res.department_id)
            {
                sb.AppendLine($"- 部门ID: {dept.id}, 上级部门ID: {dept.parentid}");
            }
            return sb.ToString();
        }
        catch (Exception ex) { return $"执行异常: {ex.Message}"; }
    }

    [Description("获取全量成员的 UserID 及其所属部门 ID 的映射关系。当需要确认某个 UserID 属于哪个部门时使用。")]
    public static async Task<string> GetUserDepartmentMapping(string cursor = null)
    {
        try
        {
            var res = await _weComService.GetUserAndDeptList(cursor);
            if (res.ErrCode != 0) return $"获取映射失败: {res.ErrMsg}。注意：此接口通常需要通讯录同步权限。";

            var sb = new StringBuilder($"成员-部门关系列表 (游标: {res.next_cursor})：\n");
            // 为了防止数据过多撑爆 AI 的 Context，这里可以只取前 50 条或进行摘要
            foreach (var mapping in res.dept_user.Take(50))
            {
                sb.AppendLine($"- 账号(UserID): {mapping.userid}, 部门ID: {mapping.department}");
            }

            if (res.dept_user.Count > 50) sb.AppendLine("... (数据较多，仅显示前50条)");
            return sb.ToString();
        }
        catch (Exception ex) { return $"执行异常: {ex.Message}"; }
    }



    [Description("在企业微信中创建日程。参数：summary(标题), startTime(格式:yyyy-MM-dd HH:mm:ss), endTime(可选,不填默认1小时后), location(可选,地点), attendees(可选,参与人userid用逗号分隔), description(可选,描述)")]
    public static async Task<string> CreateSchedule(
        string summary,
        string startTime,
        string endTime = null,
        string location = null,
        string attendees = null,
        string description = null)
    {
        try
        {
            // 1. 时间处理
            if (!DateTime.TryParse(startTime, out DateTime startDt))
                return "错误：开始时间格式不正确。请使用 yyyy-MM-dd HH:mm:ss";

            DateTime endDt;
            if (string.IsNullOrEmpty(endTime))
                endDt = startDt.AddHours(1);
            else if (!DateTime.TryParse(endTime, out endDt))
                return "错误：结束时间格式不正确。";

            // 2. 构造参与者列表
            var attendeeList = new List<Attendee>();
            if (!string.IsNullOrEmpty(attendees))
            {
                foreach (var id in attendees.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    attendeeList.Add(new Attendee { userid = id.Trim() });
                }
            }

            // 3. 构造请求对象
            var request = new WeChatScheduleRequest
            {
                 Schedule = new ScheduleInfo
                {
                    summary = summary,
                    location = location,
                    description = description,
                    start_time = ToUnixTimestamp(startDt),
                    end_time = ToUnixTimestamp(endDt),
                    attendees = attendeeList.Any() ? attendeeList : null,
                    reminders = new ReminderInfo { is_remind = 1, remind_before_event_secs = 900 }
                }
            };

            // 4. 调用服务
            string scheduleId = await _weComService.CreateSchedule(request);

            if (!string.IsNullOrEmpty(scheduleId))
                return $"日程创建成功！日程ID: {scheduleId}，标题: {summary}, 时间: {startDt:MM-dd HH:mm}";
            else
                return "日程创建失败，请检查企业微信后台配置。";
        }
        catch (Exception ex)
        {
            return $"执行出错: {ex.Message}";
        }
    }

    private static uint ToUnixTimestamp(DateTime dateTime)
    {
        return (uint)((DateTimeOffset)dateTime.ToLocalTime()).ToUnixTimeSeconds();
    }
}
