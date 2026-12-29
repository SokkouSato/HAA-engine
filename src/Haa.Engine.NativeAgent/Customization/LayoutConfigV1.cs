using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Engine.Maa;

namespace Haa.Engine.NativeAgent.Customization;

/// <summary>
/// Resolution-independent ROI stored in normalized [0..1] coordinates relative to a reference viewport.
/// </summary>
public readonly record struct NormalizedRoi(
    double X,
    double Y,
    double Width,
    double Height,
    int ReferenceWidth = LayoutConfigV1.DefaultReferenceWidth,
    int ReferenceHeight = LayoutConfigV1.DefaultReferenceHeight)
{
    /// <summary>
    /// Scales this normalized ROI into pixel coordinates for <paramref name="targetWidth"/> x <paramref name="targetHeight"/>,
    /// applying aspect-preserving letterbox/pillarbox offsets and clamping to [0..targetWidth] / [0..targetHeight].
    /// </summary>
    public MaaRect ScaleToViewport(int targetWidth, int targetHeight)
        => ScaleToViewport(
            targetWidth,
            targetHeight,
            ReferenceWidth > 0 ? ReferenceWidth : LayoutConfigV1.DefaultReferenceWidth,
            ReferenceHeight > 0 ? ReferenceHeight : LayoutConfigV1.DefaultReferenceHeight);

    /// <summary>
    /// Scales this normalized ROI using explicit reference viewport dimensions.
    /// </summary>
    public MaaRect ScaleToViewport(int targetWidth, int targetHeight, int referenceWidth, int referenceHeight)
    {
        if (targetWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetWidth), "Target width must be greater than 0.");
        if (targetHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetHeight), "Target height must be greater than 0.");
        if (referenceWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(referenceWidth), "Reference width must be greater than 0.");
        if (referenceHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(referenceHeight), "Reference height must be greater than 0.");

        var scale = Math.Min((double)targetWidth / referenceWidth, (double)targetHeight / referenceHeight);
        var contentWidth = referenceWidth * scale;
        var contentHeight = referenceHeight * scale;
        var offsetX = (targetWidth - contentWidth) * 0.5;
        var offsetY = (targetHeight - contentHeight) * 0.5;

        var x = (int)Math.Round(offsetX + X * contentWidth, MidpointRounding.AwayFromZero);
        var y = (int)Math.Round(offsetY + Y * contentHeight, MidpointRounding.AwayFromZero);
        var w = (int)Math.Round(Width * contentWidth, MidpointRounding.AwayFromZero);
        var h = (int)Math.Round(Height * contentHeight, MidpointRounding.AwayFromZero);

        x = Math.Clamp(x, 0, targetWidth);
        y = Math.Clamp(y, 0, targetHeight);
        w = Math.Clamp(w, 0, targetWidth - x);
        h = Math.Clamp(h, 0, targetHeight - y);

        return new MaaRect(x, y, w, h);
    }
}

public sealed record LayoutConfigParseResult(
    bool IsValid,
    LayoutConfigV1? Config,
    string? Error);

/// <summary>
/// NativeAOT-safe layout.v1.json configuration holding normalized ROIs, matching thresholds, and timeouts.
/// </summary>
public sealed class LayoutConfigV1
{
    public const int ExpectedSchemaVersion = 1;
    public const int DefaultReferenceWidth = 1280;
    public const int DefaultReferenceHeight = 720;
    public const int MinTimeoutMs = 50;
    public const int MaxTimeoutMs = 600_000;

    public int SchemaVersion { get; }
    public int ReferenceWidth { get; }
    public int ReferenceHeight { get; }
    public IReadOnlyDictionary<string, NormalizedRoi> Rois { get; }
    public IReadOnlyDictionary<string, double> Thresholds { get; }
    public IReadOnlyDictionary<string, int> TimeoutsMs { get; }

    private LayoutConfigV1(
        int schemaVersion,
        int referenceWidth,
        int referenceHeight,
        Dictionary<string, NormalizedRoi> rois,
        Dictionary<string, double> thresholds,
        Dictionary<string, int> timeoutsMs)
    {
        SchemaVersion = schemaVersion;
        ReferenceWidth = referenceWidth;
        ReferenceHeight = referenceHeight;
        Rois = rois;
        Thresholds = thresholds;
        TimeoutsMs = timeoutsMs;
    }

    public bool TryScaleRoi(string name, int targetWidth, int targetHeight, out MaaRect rect)
    {
        if (!string.IsNullOrWhiteSpace(name) && Rois.TryGetValue(name, out var roi))
        {
            rect = roi.ScaleToViewport(targetWidth, targetHeight, ReferenceWidth, ReferenceHeight);
            return true;
        }
        rect = default;
        return false;
    }

    public MaaRect ScaleRoi(string name, int targetWidth, int targetHeight)
    {
        if (!Rois.TryGetValue(name, out var roi))
            throw new KeyNotFoundException($"ROI '{name}' was not found in layout config.");
        return roi.ScaleToViewport(targetWidth, targetHeight, ReferenceWidth, ReferenceHeight);
    }

    public double GetThreshold(string name, double fallback)
        => !string.IsNullOrWhiteSpace(name) && Thresholds.TryGetValue(name, out var val) ? val : fallback;

    public int GetTimeoutMs(string name, int fallback)
        => !string.IsNullOrWhiteSpace(name) && TimeoutsMs.TryGetValue(name, out var val) ? val : fallback;

    public static LayoutConfigParseResult LoadFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Fail("Layout config path cannot be empty.");
        if (!File.Exists(path))
            return Fail($"Layout config file not found: '{path}'.");

        try
        {
            var json = File.ReadAllText(path);
            return Parse(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"Failed to read layout config '{path}': {ex.Message}");
        }
    }

    public static LayoutConfigParseResult Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Fail("Layout config JSON cannot be empty.");

        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            return Fail($"Invalid JSON in layout config: {ex.Message}");
        }

        if (rootNode is not JsonObject root)
            return Fail("Layout config root must be a JSON object.");

        if (!root.TryGetPropertyValue("schemaVersion", out var schemaNode) ||
            !TryReadExactInt(schemaNode, out var schemaVersion))
        {
            return Fail("Field 'schemaVersion' is required and must be integer 1.");
        }

        if (schemaVersion != ExpectedSchemaVersion)
            return Fail($"Unsupported schemaVersion '{schemaVersion}'; expected {ExpectedSchemaVersion}.");

        var referenceWidth = DefaultReferenceWidth;
        if (root.TryGetPropertyValue("referenceWidth", out var refWNode) && refWNode is not null)
        {
            if (!TryReadExactInt(refWNode, out referenceWidth) || referenceWidth <= 0)
                return Fail("Field 'referenceWidth' must be a positive integer (> 0).");
        }

        var referenceHeight = DefaultReferenceHeight;
        if (root.TryGetPropertyValue("referenceHeight", out var refHNode) && refHNode is not null)
        {
            if (!TryReadExactInt(refHNode, out referenceHeight) || referenceHeight <= 0)
                return Fail("Field 'referenceHeight' must be a positive integer (> 0).");
        }

        var defaultNormalized = false;
        if (root.TryGetPropertyValue("normalized", out var normNode) && normNode is not null)
        {
            if (!TryReadBool(normNode, out defaultNormalized))
                return Fail("Field 'normalized' must be a boolean.");
        }

        var rois = new Dictionary<string, NormalizedRoi>(StringComparer.Ordinal);
        if (root.TryGetPropertyValue("rois", out var roisNode) && roisNode is not null)
        {
            if (roisNode is not JsonObject roisObj)
                return Fail("Field 'rois' must be a JSON object.");

            foreach (var kv in roisObj)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    return Fail("ROI key cannot be empty or whitespace.");
                if (!TryParseRoi(kv.Key, kv.Value, defaultNormalized, referenceWidth, referenceHeight, out var roi, out var roiErr))
                    return Fail(roiErr!);
                rois[kv.Key] = roi;
            }
        }

        var thresholds = new Dictionary<string, double>(StringComparer.Ordinal);
        if (root.TryGetPropertyValue("thresholds", out var thresholdsNode) && thresholdsNode is not null)
        {
            if (thresholdsNode is not JsonObject thresholdsObj)
                return Fail("Field 'thresholds' must be a JSON object.");

            foreach (var kv in thresholdsObj)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    return Fail("Threshold key cannot be empty or whitespace.");
                if (!TryReadFiniteDouble(kv.Value, out var value) || value <= 0.0 || value > 1.0)
                    return Fail($"Threshold '{kv.Key}' must be a finite number in (0, 1].");
                thresholds[kv.Key] = value;
            }
        }

        var timeoutsMs = new Dictionary<string, int>(StringComparer.Ordinal);
        if (root.TryGetPropertyValue("timeoutsMs", out var timeoutsNode) && timeoutsNode is not null)
        {
            if (timeoutsNode is not JsonObject timeoutsObj)
                return Fail("Field 'timeoutsMs' must be a JSON object.");

            foreach (var kv in timeoutsObj)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    return Fail("Timeout key cannot be empty or whitespace.");
                if (!TryReadExactInt(kv.Value, out var ms) || ms < MinTimeoutMs || ms > MaxTimeoutMs)
                    return Fail($"Timeout '{kv.Key}' must be an integer in [{MinTimeoutMs}, {MaxTimeoutMs}].");
                timeoutsMs[kv.Key] = ms;
            }
        }

        return new LayoutConfigParseResult(
            true,
            new LayoutConfigV1(schemaVersion, referenceWidth, referenceHeight, rois, thresholds, timeoutsMs),
            null);
    }

    private static bool TryParseRoi(
        string key,
        JsonNode? node,
        bool defaultNormalized,
        int referenceWidth,
        int referenceHeight,
        out NormalizedRoi roi,
        out string? error)
    {
        roi = default;
        error = null;

        var isNormalized = defaultNormalized;
        double x, y, width, height;

        if (node is JsonArray arr)
        {
            if (!TryReadRectArray(key, arr, out x, out y, out width, out height, out error))
                return false;
        }
        else if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue("normalized", out var entryNormNode) && entryNormNode is not null)
            {
                if (!TryReadBool(entryNormNode, out isNormalized))
                {
                    error = $"ROI '{key}' field 'normalized' must be a boolean.";
                    return false;
                }
            }

            if (TryGetRectArrayProperty(obj, out var innerArr))
            {
                if (!TryReadRectArray(key, innerArr, out x, out y, out width, out height, out error))
                    return false;
            }
            else if (TryReadRectObjectFields(key, obj, out x, out y, out width, out height, out error))
            {
                // Parsed via x/y/width/height fields.
            }
            else
            {
                return false;
            }
        }
        else
        {
            error = $"ROI '{key}' must be a [x, y, width, height] array or object.";
            return false;
        }

        if (x < 0.0 || y < 0.0 || width <= 0.0 || height <= 0.0)
        {
            error = $"ROI '{key}' requires x >= 0, y >= 0, width > 0, height > 0.";
            return false;
        }

        const double eps = 1e-9;
        if (isNormalized)
        {
            if (x > 1.0 + eps || y > 1.0 + eps || x + width > 1.0 + eps || y + height > 1.0 + eps)
            {
                error = $"Normalized ROI '{key}' must fit within [0, 1].";
                return false;
            }

            roi = new NormalizedRoi(
                Math.Clamp(x, 0.0, 1.0),
                Math.Clamp(y, 0.0, 1.0),
                Math.Clamp(width, 0.0, 1.0),
                Math.Clamp(height, 0.0, 1.0),
                referenceWidth,
                referenceHeight);
            return true;
        }

        if (x + width > referenceWidth + eps || y + height > referenceHeight + eps)
        {
            error = $"Pixel ROI '{key}' exceeds reference bounds {referenceWidth}x{referenceHeight}.";
            return false;
        }

        roi = new NormalizedRoi(
            Math.Clamp(x / referenceWidth, 0.0, 1.0),
            Math.Clamp(y / referenceHeight, 0.0, 1.0),
            Math.Clamp(width / referenceWidth, 0.0, 1.0),
            Math.Clamp(height / referenceHeight, 0.0, 1.0),
            referenceWidth,
            referenceHeight);
        return true;
    }

    private static bool TryGetRectArrayProperty(JsonObject obj, out JsonArray arr)
    {
        if (obj.TryGetPropertyValue("rect", out var n1) && n1 is JsonArray a1)
        {
            arr = a1;
            return true;
        }
        if (obj.TryGetPropertyValue("roi", out var n2) && n2 is JsonArray a2)
        {
            arr = a2;
            return true;
        }
        if (obj.TryGetPropertyValue("box", out var n3) && n3 is JsonArray a3)
        {
            arr = a3;
            return true;
        }
        arr = null!;
        return false;
    }

    private static bool TryReadRectArray(
        string key,
        JsonArray arr,
        out double x,
        out double y,
        out double width,
        out double height,
        out string? error)
    {
        x = y = width = height = 0.0;
        error = null;

        if (arr.Count != 4)
        {
            error = $"ROI '{key}' must have exactly 4 elements [x, y, width, height].";
            return false;
        }

        if (!TryReadFiniteDouble(arr[0], out x) ||
            !TryReadFiniteDouble(arr[1], out y) ||
            !TryReadFiniteDouble(arr[2], out width) ||
            !TryReadFiniteDouble(arr[3], out height))
        {
            error = $"ROI '{key}' elements must be finite numbers.";
            return false;
        }

        return true;
    }

    private static bool TryReadRectObjectFields(
        string key,
        JsonObject obj,
        out double x,
        out double y,
        out double width,
        out double height,
        out string? error)
    {
        x = y = width = height = 0.0;
        error = null;

        if (!obj.TryGetPropertyValue("x", out var xNode) || !TryReadFiniteDouble(xNode, out x) ||
            !obj.TryGetPropertyValue("y", out var yNode) || !TryReadFiniteDouble(yNode, out y))
        {
            error = $"ROI '{key}' object must specify numeric 'x' and 'y' (or a 4-element 'rect' array).";
            return false;
        }

        var wNode = obj.TryGetPropertyValue("width", out var wn) ? wn : (obj.TryGetPropertyValue("w", out var wn2) ? wn2 : null);
        var hNode = obj.TryGetPropertyValue("height", out var hn) ? hn : (obj.TryGetPropertyValue("h", out var hn2) ? hn2 : null);
        if (!TryReadFiniteDouble(wNode, out width) || !TryReadFiniteDouble(hNode, out height))
        {
            error = $"ROI '{key}' object must specify numeric 'width'/'w' and 'height'/'h'.";
            return false;
        }

        return true;
    }

    private static bool TryReadBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue jv)
            return false;
        var kind = jv.GetValueKind();
        if (kind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        return jv.TryGetValue(out value);
    }

    private static bool TryReadExactInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jv || jv.GetValueKind() != JsonValueKind.Number)
            return false;
        if (jv.TryGetValue<int>(out value))
            return true;
        if (jv.TryGetValue<double>(out var dv) &&
            double.IsFinite(dv) &&
            Math.Truncate(dv) == dv &&
            dv >= int.MinValue &&
            dv <= int.MaxValue)
        {
            value = (int)dv;
            return true;
        }
        return false;
    }

    private static bool TryReadFiniteDouble(JsonNode? node, out double value)
    {
        value = 0.0;
        if (node is not JsonValue jv || jv.GetValueKind() != JsonValueKind.Number)
            return false;
        return jv.TryGetValue(out value) && double.IsFinite(value);
    }

    private static LayoutConfigParseResult Fail(string error) => new(false, null, error);
}
