using Core.Models;

namespace Core.Interfaces;

public interface IWeChatService
{
    Task<string> GetAccessToken();

    Task<DeptSimpleListResponse> GetDepartmentsimplelist(int? parentId = null);

    Task<DeptListResponse> GetDepartmentList(int? parentId = null);

    Task<List<MeetingRoom>> GetMeetingRooms();

    Task<List<UserDetail>> GetAllUsersAsync();

    Task<UserListIdResponse> GetUserAndDeptList(string cursor = null);

    Task<string> CreateSchedule(WeChatScheduleRequest request);

    Task<ScheduleDetail> GetScheduleDetailAsync(string scheduleId);

    Task<bool> UpdateScheduleAsync(ScheduleDetail detail);

    Task<bool> DeleteSchedule(string scheduleId);
}
