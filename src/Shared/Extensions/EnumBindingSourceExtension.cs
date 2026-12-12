using System.Windows.Markup;

namespace Shared.Extensions;

public class EnumBindingSourceExtension : MarkupExtension
{
    private Type _enumType;
    public Type EnumType
    {
        get => _enumType;
        set
        {
            if (value != _enumType)
            {
                if (value != null)
                {
                    Type enumType = Nullable.GetUnderlyingType(value) ?? value;
                    if (!enumType.IsEnum)
                        throw new ArgumentException("Type must be an Enum.");
                }
                _enumType = value;
            }
        }
    }

    public EnumBindingSourceExtension() { }
    public EnumBindingSourceExtension(Type enumType) => EnumType = enumType;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (_enumType == null) return null;
        return Enum.GetValues(_enumType);
    }
}