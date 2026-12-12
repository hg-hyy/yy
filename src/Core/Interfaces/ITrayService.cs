namespace Core.Interfaces;

public interface ITrayService
{
    void Initialize();
    void ShowBalloon(string title, string message);
}
