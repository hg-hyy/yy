using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows.Data;

namespace Shared.Converters;

// ── bool → double (opacity) ──────────────────────────
public class BoolToDoubleConverter : IValueConverter
{
    public object Convert(object v, Type t, object p, CultureInfo c)
    {
        bool isTrue = v is bool b && b;
        if (p is string parts)
        {
            var arr = parts.Split('|');
            return isTrue
                ? double.Parse(arr[0])
                : (arr.Length > 1 ? double.Parse(arr[1]) : 0.0);
        }
        return isTrue ? 1.0 : 0.0;
    }
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotImplementedException();
}