namespace GitModule.Models;

/// <summary>提交作者身份。Git 配置优先；仅当仓库未配置时才使用应用设置传入的身份。</summary>
public sealed record GitIdentity(string Name, string Email)
{
    public bool IsValid => IsValidName(Name) && IsValidEmail(Email);

    internal static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.IndexOfAny(new[] { '<', '>', '\n', '\r', '\0' }) < 0;
    }

    internal static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        if (email.IndexOfAny(new[] { '<', '>', '\n', '\r', '\0', ' ', '\t' }) >= 0) return false;
        return email.Contains('@');
    }
}
