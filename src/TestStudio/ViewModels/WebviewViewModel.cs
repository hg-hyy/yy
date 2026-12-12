using Core.Events;
namespace TestStudio.ViewModels;

public class WebviewViewModel : BindableBase
{
    private IEventAggregator _ea;

    public WebviewViewModel(IEventAggregator eventAggregator)
    {
        _ea = eventAggregator;

        _ea.GetEvent<LoadingOverlayEvent>().Subscribe(OnLoadingOverlay);
    }


    #region 加载条

    private void OnLoadingOverlay(bool show)
    {
        LoadingOverlayVisibility = show;
        IsProgressVisible = show;
    }

    private bool _loadingOverlayVisibility = false;
    public bool LoadingOverlayVisibility
    {
        get => _loadingOverlayVisibility;
        set => SetProperty(ref _loadingOverlayVisibility, value);
    }

    private bool _isProgressVisible = false;
    public bool IsProgressVisible
    {
        get => _isProgressVisible;
        set => SetProperty(ref _isProgressVisible, value);
    }

    #endregion
}