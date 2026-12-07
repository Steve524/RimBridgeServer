using System;
using System.Collections.Generic;

namespace RimBridgeServer.Core;

public sealed class UiLabelInferenceItem
{
    public float X { get; set; }

    public float Y { get; set; }

    public float Width { get; set; }

    public float Height { get; set; }

    // An actionable element without its own label, for example Widgets.ButtonInvisible or a table checkbox.
    public bool NeedsLabel { get; set; }

    // The text of a label element. Null or empty for other elements.
    public string LabelText { get; set; }
}

// Many game controls draw their text with Widgets.Label and then click through an unlabelled Widgets.ButtonInvisible
// in the same rect: tabs, subtle buttons, text dropdowns and list rows. This gives such a button the text of a label
// that lies inside it. TabDrawer draws all tab buttons first and the labels after them, so draw order is not used.
public static class UiLabelInference
{
    // A button that contains more labels than this is a large click area, for example a whole panel. One of its labels
    // would not name it.
    public const int MaxContainedLabels = 6;

    private readonly struct LabelBox
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Right;
        public readonly float Bottom;
        public readonly float CenterX;
        public readonly float CenterY;
        public readonly string Text;

        public LabelBox(UiLabelInferenceItem item)
        {
            X = item.X;
            Y = item.Y;
            Right = item.X + item.Width;
            Bottom = item.Y + item.Height;
            CenterX = item.X + item.Width * 0.5f;
            CenterY = item.Y + item.Height * 0.5f;
            Text = item.LabelText.Trim();
        }
    }

    // Returns the inferred label for each item, or null. Uses screen rects in one coordinate space.
    public static string[] InferLabels(IReadOnlyList<UiLabelInferenceItem> items)
    {
        if (items == null)
            throw new ArgumentNullException(nameof(items));

        var count = items.Count;
        var result = new string[count];
        var labelCount = 0;
        for (var index = 0; index < count; index++)
        {
            if (!string.IsNullOrWhiteSpace(items[index].LabelText))
                labelCount++;
        }

        if (labelCount == 0)
            return result;

        var labels = new LabelBox[labelCount];
        var write = 0;
        for (var index = 0; index < count; index++)
        {
            var item = items[index];
            if (!string.IsNullOrWhiteSpace(item.LabelText))
                labels[write++] = new LabelBox(item);
        }

        for (var index = 0; index < count; index++)
        {
            var button = items[index];
            if (!button.NeedsLabel || button.Width <= 0f || button.Height <= 0f)
                continue;

            var bx = button.X;
            var by = button.Y;
            var bRight = bx + button.Width;
            var bBottom = by + button.Height;
            var contained = 0;
            var best = -1;
            var bestArea = 0f;

            for (var li = 0; li < labels.Length; li++)
            {
                ref readonly var label = ref labels[li];
                if (label.CenterX < bx || label.CenterX > bRight || label.CenterY < by || label.CenterY > bBottom)
                    continue;

                contained++;
                if (contained > MaxContainedLabels)
                    break;

                var iw = Math.Min(bRight, label.Right) - Math.Max(bx, label.X);
                var ih = Math.Min(bBottom, label.Bottom) - Math.Max(by, label.Y);
                var area = iw <= 0f || ih <= 0f ? 0f : iw * ih;
                if (best < 0 || area > bestArea)
                {
                    best = li;
                    bestArea = area;
                }
            }

            if (best >= 0 && contained <= MaxContainedLabels)
                result[index] = labels[best].Text;
        }

        return result;
    }

    // For a button that stays without a label, as in a table cell: the nearest label to its left on the same row, and
    // the nearest label above it in the same column. PawnTable cells, such as work priorities, get the pawn name and
    // the column header this way. labels is the result of InferLabels.
    public static (string[] Rows, string[] Columns) InferTableContext(IReadOnlyList<UiLabelInferenceItem> items, string[] labels)
    {
        if (items == null)
            throw new ArgumentNullException(nameof(items));
        if (labels == null || labels.Length != items.Count)
            throw new ArgumentException("labels must have one entry for each item.", nameof(labels));

        var count = items.Count;
        var rows = new string[count];
        var columns = new string[count];
        var labelCount = 0;
        for (var i = 0; i < count; i++)
        {
            if (!string.IsNullOrWhiteSpace(items[i].LabelText))
                labelCount++;
        }

        if (labelCount == 0)
            return (rows, columns);

        var labelBoxes = new LabelBox[labelCount];
        var write = 0;
        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            if (!string.IsNullOrWhiteSpace(item.LabelText))
                labelBoxes[write++] = new LabelBox(item);
        }

        for (var index = 0; index < count; index++)
        {
            var button = items[index];
            if (!button.NeedsLabel || labels[index] != null || button.Width <= 0f || button.Height <= 0f)
                continue;

            var bx = button.X;
            var by = button.Y;
            var centerX = bx + button.Width * 0.5f;
            var centerY = by + button.Height * 0.5f;
            var bestRowIdx = -1;
            var bestRowRight = float.MinValue;
            var bestColIdx = -1;
            var bestColBottom = float.MinValue;

            for (var li = 0; li < labelBoxes.Length; li++)
            {
                ref readonly var label = ref labelBoxes[li];
                if (centerY >= label.Y && centerY <= label.Bottom && label.Right <= bx + 1f)
                {
                    if (bestRowIdx < 0 || label.Right > bestRowRight)
                    {
                        bestRowIdx = li;
                        bestRowRight = label.Right;
                    }
                }

                if (centerX >= label.X && centerX <= label.Right && label.Bottom <= by + 1f)
                {
                    if (bestColIdx < 0 || label.Bottom > bestColBottom)
                    {
                        bestColIdx = li;
                        bestColBottom = label.Bottom;
                    }
                }
            }

            if (bestRowIdx >= 0)
                rows[index] = labelBoxes[bestRowIdx].Text;
            if (bestColIdx >= 0)
                columns[index] = labelBoxes[bestColIdx].Text;
        }

        return (rows, columns);
    }
}
