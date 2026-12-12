using Core.Events;

namespace TestStudio.ViewModels;

public class DebugToolbarViewModel : BindableBase
{


    public DelegateCommand RunAllCommand { get; set; }

    public DelegateCommand RunPickCommand { get; set; }

    public DelegateCommand StopCommand { get; set; }
    public DelegateCommand PrevCommand { get; set; }
    public DelegateCommand NextCommand { get; set; }

    private readonly IEventAggregator _ea;

    public DebugToolbarViewModel(IEventAggregator eventAggregator)
    {
        _ea = eventAggregator;

        RunAllCommand = new DelegateCommand(OnRunAll);

        RunPickCommand = new DelegateCommand(OnRunPick);

        StopCommand = new DelegateCommand(OnStop);

    }

    private void OnStop()
    {
        _ea.GetEvent<StopEvent>().Publish();
    }

    private void OnRunPick()
    {
        _ea.GetEvent<RunPickEvent>().Publish();

    }

    private void OnRunAll()
    {
        _ea.GetEvent<RunAllEvent>().Publish();

    }
}
