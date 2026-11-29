using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nib.Core.Diagnostics;
using Nib.Core.Ink;
using Nib.Core.Layout;
using Nib.Core.Model;

namespace Nib.Core.Serialization;

/// <summary>Source-generated JSON (no reflection: Native AOT and trimming safe, fast startup).</summary>
[JsonSourceGenerationOptions(
    WriteIndented = false,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = new[] { typeof(PressureCurveJsonConverter) })]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(PageLayout))]
[JsonSerializable(typeof(PageDefaults))]
[JsonSerializable(typeof(BackgroundSpec))]
[JsonSerializable(typeof(PerfTargets))]
[JsonSerializable(typeof(PerfReport))]
[JsonSerializable(typeof(PerfMeasurements))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public partial class NibJsonContext : JsonSerializerContext
{
}

public static class NibJson
{
    private static readonly NibJsonContext IndentedContext = new(new JsonSerializerOptions(NibJsonContext.Default.Options) { WriteIndented = true });

    public static string Serialize(PageLayout v) => JsonSerializer.Serialize(v, NibJsonContext.Default.PageLayout);
    /// <summary>Null for missing or damaged JSON (the caller uses defaults): one bad row must not stop a whole list from loading.</summary>
    public static PageLayout? DeserializePageLayout(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        try
        {
            var layout = JsonSerializer.Deserialize(s, NibJsonContext.Default.PageLayout);
            if (layout is null) return null;
            return layout with
            {
                Paper = layout.Paper ?? PaperSize.A4,
                Background = layout.Background ?? BackgroundSpec.Blank,
            };
        }
        catch (JsonException) { return null; }
    }

    public static string? Serialize(PageDefaults? v) => v is null ? null : JsonSerializer.Serialize(v, NibJsonContext.Default.PageDefaults);
    /// <summary>Null for missing or damaged JSON (the caller uses defaults).</summary>
    public static PageDefaults? DeserializePageDefaults(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        try { return JsonSerializer.Deserialize(s, NibJsonContext.Default.PageDefaults); }
        catch (JsonException) { return null; }
    }

    public static string Serialize(AppSettings v) =>
        JsonSerializer.Serialize(v, IndentedContext.AppSettings);

    public static AppSettings? DeserializeSettings(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try
        {
            var cfg = JsonSerializer.Deserialize(s, NibJsonContext.Default.AppSettings);
            if (cfg is null) return null;
            cfg.Pens ??= new List<PenPreset>(PenPreset.DefaultFavorites());
            cfg.Highlighter ??= PenPreset.DefaultHighlighter();
            cfg.Tilt ??= new TiltSettings();
            cfg.Pointer ??= new PointerSettings();
            cfg.ToolbarItems ??= new List<string>(ToolbarLayout.Default);
            cfg.Animations ??= new AnimationSettings();
            cfg.Defaults ??= PageDefaults.AppDefaults;
            cfg.KeyMap ??= new Dictionary<string, string>();
            cfg.CollapsedNotebooks ??= new List<long>();
            cfg.CollapsedSections ??= new List<long>();
            cfg.Placement ??= new PlacementStore();
            cfg.Placement.ByMonitor ??= new Dictionary<string, SavedPlacement>();
            return cfg;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>{"kind":"Soft","points":[[0,0],[0.25,0.45],...],"inMin":0,"inMax":1}</summary>
public sealed class PressureCurveJsonConverter : JsonConverter<PressureCurve>
{
    public override PressureCurve Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected object for pressure curve.");
        var kind = PressureCurveKind.Linear;
        float inMin = 0, inMax = 1;
        List<(float X, float Y)>? pts = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException();
            string name = reader.GetString()!;
            if (!reader.Read()) throw new JsonException();
            switch (name)
            {
                case "kind":
                    if (reader.TokenType != JsonTokenType.String) throw new JsonException("Expected string for curve kind.");
                    if (!Enum.TryParse(reader.GetString(), out kind)) kind = PressureCurveKind.Linear;
                    break;
                case "inMin":
                    if (reader.TokenType != JsonTokenType.Number) throw new JsonException("Expected number for inMin.");
                    inMin = reader.GetSingle();
                    break;
                case "inMax":
                    if (reader.TokenType != JsonTokenType.Number) throw new JsonException("Expected number for inMax.");
                    inMax = reader.GetSingle();
                    break;
                case "points":
                    pts = new List<(float, float)>();
                    if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected array for points.");
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected [x,y] point array.");
                        if (!reader.Read() || reader.TokenType != JsonTokenType.Number) throw new JsonException("Expected x coordinate.");
                        float x = reader.GetSingle();
                        if (!reader.Read() || reader.TokenType != JsonTokenType.Number) throw new JsonException("Expected y coordinate.");
                        float y = reader.GetSingle();
                        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Expected end of [x,y] point.");
                        pts.Add((x, y));
                    }
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        PressureCurve curve;
        if (kind == PressureCurveKind.Custom && pts is { Count: >= 2 })
        {
            try { curve = new PressureCurve(PressureCurveKind.Custom, pts); }
            catch (ArgumentException ex) { throw new JsonException("Invalid custom pressure curve.", ex); }
        }
        else
        {
            curve = PressureCurve.FromKind(kind);
        }
        return inMin != 0 || inMax != 1 ? curve.WithCalibration(inMin, inMax) : curve;
    }

    public override void Write(Utf8JsonWriter writer, PressureCurve value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", value.Kind.ToString());
        if (value.Kind == PressureCurveKind.Custom)
        {
            writer.WriteStartArray("points");
            foreach (var (x, y) in value.Points)
            {
                writer.WriteStartArray();
                writer.WriteNumberValue(x);
                writer.WriteNumberValue(y);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        writer.WriteNumber("inMin", value.InputMin);
        writer.WriteNumber("inMax", value.InputMax);
        writer.WriteEndObject();
    }
}
