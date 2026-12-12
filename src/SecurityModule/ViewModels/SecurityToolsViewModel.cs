
namespace SecurityModule.ViewModels;
public class SecurityToolsViewModel : BindableBase, INavigationAware
{
    private int _selectedToolIndex;
    public int SelectedToolIndex
    {
        get => _selectedToolIndex;
        set => SetProperty(ref _selectedToolIndex, value);
    }

    public void OnNavigatedTo(NavigationContext navigationContext)
    {
        if (navigationContext.Parameters.ContainsKey("tab"))
        {
            SelectedToolIndex = navigationContext.Parameters.GetValue<int>("tab");
        }
    }

    public bool IsNavigationTarget(NavigationContext navigationContext) => true;
    public void OnNavigatedFrom(NavigationContext navigationContext) { }
}