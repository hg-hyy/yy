
using Newtonsoft.Json;
using System.Windows;

namespace Shared.Converters;

public class PointJsonConverter : JsonConverter<Point>
{
    public override void WriteJson(JsonWriter writer, Point value, JsonSerializer serializer)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("X");
        writer.WriteValue(value.X);
        writer.WritePropertyName("Y");
        writer.WriteValue(value.Y);
        writer.WriteEndObject();
    }

    public override Point ReadJson(JsonReader reader, Type objectType, Point existingValue, bool hasExistingValue, JsonSerializer serializer)
    {
        double x = 0, y = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.EndObject) break;
            if (reader.TokenType == JsonToken.PropertyName)
            {
                string prop = reader.Value.ToString();
                reader.Read();
                if (prop == "X") x = Convert.ToDouble(reader.Value);
                if (prop == "Y") y = Convert.ToDouble(reader.Value);
            }
        }
        return new Point(x, y);
    }
}
