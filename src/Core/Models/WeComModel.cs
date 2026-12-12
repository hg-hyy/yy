using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Core.Models;

// --- API 响应模型 ---
public class WeChatBaseResponse: BindableBase
{
    [JsonPropertyName("errcode")]
    public int ErrCode { get; set; }

    [JsonPropertyName("errmsg")]
    public string ErrMsg { get; set; }
}

public class TokenResponse : WeChatBaseResponse
{
    public string access_token { get; set; }
    public int expires_in { get; set; }
}

public class CreateScheduleResponse : WeChatBaseResponse
{
    public string schedule_id { get; set; }
}

// --- 请求模型 ---
public class WeChatScheduleRequest
{
    [JsonPropertyName("schedule")]
    public ScheduleInfo Schedule { get; set; }

    [JsonPropertyName("agentid")]
    public uint? AgentId { get; set; }
}

public class ScheduleInfo
{
    public List<string> admins { get; set; }
    public uint start_time { get; set; } // Unix 时间戳
    public uint end_time { get; set; }   // Unix 时间戳
    public uint is_whole_day { get; set; }
    public List<Attendee> attendees { get; set; }
    public string summary { get; set; }
    public string description { get; set; }
    public ReminderInfo reminders { get; set; }
    public string location { get; set; }
    public string cal_id { get; set; }
}

// --- 获取详情请求 ---
public class GetScheduleRequest
{
    public List<string> schedule_id_list { get; set; }
}


// 日程详情响应
public class GetScheduleResponse : WeChatBaseResponse
{
    public List<ScheduleDetail> schedule_list { get; set; }
}

public class ScheduleDataDisplay : BindableBase
{
    // 日程 ID (用于 API 调用)
    public string Id { get; set; }

    private string _summary;
    public string Summary
    {
        get => _summary;
        set => SetProperty(ref _summary, value);
    }

    private string _timeStr;
    public string TimeStr
    {
        get => _timeStr;
        set => SetProperty(ref _timeStr, value);
    }

    // 原始开始时间 (用于排序)
    public uint StartTime { get; set; }
}

public class ScheduleDetail
{
    public string schedule_id { get; set; }
    public List<string> admins { get; set; }
    public List<AttendeeInfo> attendees { get; set; }
    public string summary { get; set; }
    public string description { get; set; }
    public ReminderInfo reminders { get; set; }
    public string location { get; set; }
    public uint status { get; set; } // 0-正常;1-已取消
    public uint start_time { get; set; }
    public uint end_time { get; set; }
    public uint is_whole_day { get; set; }
    public string cal_id { get; set; }
}

public class AttendeeInfo
{
    public string userid { get; set; }
    public uint response_status { get; set; } // 0-未处理, 2-接受, 4-拒绝等
}

public class Attendee
{
    public string userid { get; set; }
}

public class ReminderInfo
{
    public int is_remind { get; set; }
    public uint? remind_before_event_secs { get; set; }
    public List<int> remind_time_diffs { get; set; }
    public int is_repeat { get; set; }
    public uint repeat_type { get; set; }
    public uint repeat_until { get; set; }
    public uint is_custom_repeat { get; set; }
    public uint repeat_interval { get; set; }
    public List<uint> repeat_day_of_week { get; set; }
    public List<uint> repeat_day_of_month { get; set; }
    public int timezone { get; set; } = 8; // 默认北京时间
}


public class WeChatUser : BindableBase
{
    public string userid { get; set; }
    public string name { get; set; }
}

public class UserListResponse
{
    public int errcode { get; set; }
    public List<WeChatUser> userlist { get; set; }
}


// --- 获取成员 ID 列表 ---
public class UserListIdRequest
{
    public string cursor { get; set; }
    public int limit { get; set; } = 10000;
}

public class UserListIdResponse : WeChatBaseResponse
{
    public string next_cursor { get; set; }
    public List<DeptUserMapping> dept_user { get; set; }
}

public class DeptUserMapping
{
    public string userid { get; set; }
    public int department { get; set; }
}

// --- 获取部门列表 ---
public class DeptSimpleListResponse : WeChatBaseResponse
{
    public List<DeptInfo> department_id { get; set; }
}

public class DeptInfo
{
    public int id { get; set; }
    public string name { get; set; }     // <--- 新增此字段
    public int parentid { get; set; }
    public uint order { get; set; }
}


public class DeptListResponse : WeChatBaseResponse
{
    public List<DeptInfo> department { get; set; } // 注意:此处的 JSON Key 是 department
}


public class UserDetail : WeChatUser
{
    public List<int> department { get; set; } // 用户所属部门列表
    public string mobile { get; set; }
    public string position { get; set; } // 职位

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
}

public class UserListDetailResponse : WeChatBaseResponse
{
    public List<UserDetail> userlist { get; set; }
}


public class MeetingRoom
{
    public int meetingroom_id { get; set; }
    public string name { get; set; }
    public int capacity { get; set; }
    public string city { get; set; }
    public string building { get; set; }
    public string floor { get; set; }
    public List<int> equipment { get; set; }
    public int need_approval { get; set; }
}

// --- API 响应模型 ---
public class MeetingRoomListResponse : WeChatBaseResponse
{
    public List<MeetingRoom> meetingroom_list { get; set; }
}

public class WeChatConfig : BindableBase
{
    private string _weComCorpId = "ww9f13503cc49d68c2";
    public string WeComCorpId
    {
        get => _weComCorpId;
        set => SetProperty(ref _weComCorpId, value);
    }

    // ★ 2026-11-18(凭据卫生 P0):这几项曾是真实凭据的默认值,现已清空.
    //   老配置里的旧值由 LegacyCredentialDefaults 在加载时清掉;旧值必须轮换.
    private string _weComSecret = string.Empty;
    public string WeComSecret
    {
        get => _weComSecret;
        set => SetProperty(ref _weComSecret, value);
    }

    private string _weComAccessToken = string.Empty;
    public string WeComAccessToken
    {
        get => _weComAccessToken;
        set => SetProperty(ref _weComAccessToken, value);
    }

    public ObservableCollection<ScheduleDataDisplay> HistorySchedules { get; set; } = new();

    private DateTime _weComTokenExpireTime = DateTime.MinValue;
    public DateTime WeComTokenExpireTime
    {
        get => _weComTokenExpireTime;
        set => SetProperty(ref _weComTokenExpireTime, value);
    }

    // --- 新增回调服务器配置 ---
    private string _callbackToken = string.Empty; // 企业微信后台随机获取的 Token
    public string CallbackToken { get => _callbackToken; set => SetProperty(ref _callbackToken, value); }

    private string _callbackEncodingAesKey = string.Empty; // 企业微信后台随机获取的 EncodingAESKey
    public string CallbackEncodingAesKey { get => _callbackEncodingAesKey; set => SetProperty(ref _callbackEncodingAesKey, value); }

    private int _callbackPort = 56611; // 监听端口
    public int CallbackPort { get => _callbackPort; set => SetProperty(ref _callbackPort, value); }

    private string _callbackUrl = "192.168.1.2"; // 路由Ip
    public string CallbackUrl { get => _callbackUrl; set => SetProperty(ref _callbackUrl, value); }

    private string _callbackPath = "/wechat/"; // 路由路径
    public string CallbackPath { get => _callbackPath; set => SetProperty(ref _callbackPath, value); }
}
