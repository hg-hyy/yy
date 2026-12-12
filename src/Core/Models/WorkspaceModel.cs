namespace Core.Models;

public class WorkspaceModel : BindableBase
{
    private string _name;
    public string Name { get => _name; set => SetProperty(ref _name, value); }

    private string _description;
    public string Description { get => _description; set => SetProperty(ref _description, value); }

    // 工作空间下的产品
    public Dictionary<string, ProductModel> ProductModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // 该工作空间最后活跃的产品
    public string LastProductName { get; set; } = "";
}
