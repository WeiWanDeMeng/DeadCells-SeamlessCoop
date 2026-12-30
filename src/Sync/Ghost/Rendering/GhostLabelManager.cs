using dc;
using SeamlessCoop.Core.Abstractions;
using SeamlessCoop.Core.Models;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using dc.libs.heaps.slib;

namespace SeamlessCoop.Ghost.Rendering;

/// <summary>
/// Manages nickname labels for ghost entities.
/// </summary>
public sealed class GhostLabelManager : IGhostRenderer
{
    private readonly Dictionary<dc.Entity, GhostLabelState> _labels = new();
    private readonly List<dc.Entity> _staleLabels = new();
    private readonly IDisplayScaleProvider _scaleProvider;

    private const double LabelYOffset = -80.0;
    private const double LabelAlpha = 0.8;

    public GhostLabelManager(IDisplayScaleProvider scaleProvider)
    {
        _scaleProvider = scaleProvider ?? throw new ArgumentNullException(nameof(scaleProvider));
    }

    public void SetLabel(dc.Entity entity, string? text)
    {
        if (entity == null) return;

        var normalizedText = NormalizeText(text);

        if (_labels.TryGetValue(entity, out var existing))
        {
            if (existing.IsAttached)
            {
                existing.UpdateText(normalizedText);
                return;
            }

            existing.Remove();
            _labels.Remove(entity);
        }

        CreateLabel(entity, normalizedText);
    }

    public void UpdateLabels()
    {
        if (_labels.Count == 0) return;

        var targetScale = _scaleProvider.GetNicknameScale();
        _staleLabels.Clear();

        foreach (var pair in _labels)
        {
            var entity = pair.Key;
            var state = pair.Value;
            var label = state.Label;

            if (!IsValidLabel(entity, label))
            {
                if (entity != null)
                    _staleLabels.Add(entity);
                continue;
            }

            UpdateLabelPosition(entity, label, targetScale);
        }

        CleanupStaleLabels();
    }

    public void CleanupStaleLabels()
    {
        if (_staleLabels.Count == 0) return;

        foreach (var entity in _staleLabels)
        {
            _labels.Remove(entity);
        }
    }

    private void CreateLabel(dc.Entity entity, string text)
    {
        try
        {
            var nicknameColor = dc.ui.Text.Class.COLORS.get("ST".AsHaxeString());
            var label = Assets.Class.makeText(text.AsHaxeString(), nicknameColor, null, entity.spr);
            label.alpha = LabelAlpha;
            label.textColor = nicknameColor;
            UpdateLabelPosition(entity, label, _scaleProvider.GetNicknameScale());

            _labels[entity] = new GhostLabelState(label, text);
        }
        catch
        {
            // Label creation failed
        }
    }

    private static void UpdateLabelPosition(dc.Entity entity, dc.ui.Text label, double targetScale)
    {
        label.customScale = targetScale;
        label.onResize();

        // Counter the sprite flip, then center the actual glyph run in sprite space.
        var scale = System.Math.Abs(label.scaleX);
        label.scaleX = entity.spr.scaleX < 0 ? -scale : scale;
        label.x = -0.5 * label.textWidth * label.scaleX;
        label.y = LabelYOffset;
    }

    private static bool IsValidLabel(dc.Entity? entity, dc.ui.Text? label)
    {
        return entity != null &&
               label != null &&
               entity.spr != null &&
               label.parent != null;
    }

    private static string NormalizeText(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? "Guest" : text;
    }
}
