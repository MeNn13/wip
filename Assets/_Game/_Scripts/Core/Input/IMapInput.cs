using UnityEngine;

namespace Warfront.Core.Input
{
    // Координаты указателя и приращение колеса относятся к текущему кадру.
    public interface IMapInput
    {
        Vector2 Pointer { get; }
        float Zoom { get; }
        bool DragStarted { get; }
        bool DragHeld { get; }
        bool InspectHeld { get; }
        int? RequestedMode { get; }
        bool ToggleSymbols { get; }
        bool ToggleLabels { get; }
        bool ToggleGuide { get; }
        bool Cancel { get; }
    }
}
