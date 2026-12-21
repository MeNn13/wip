using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Warfront.Core.Input
{
    public sealed class MapInput : IMapInput, IDisposable
    {
        private readonly InputActionMap map;
        private readonly InputAction pointer, zoom, drag, inspect, symbols, labels, guide, cancel;
        private readonly InputAction[] modes;
        private readonly bool enabledHere;

        public static IMapInput FromProject() => new MapInput(UnityEngine.InputSystem.InputSystem.actions);

        public MapInput(InputActionAsset actions)
        {
            if (!actions) throw new ArgumentNullException(nameof(actions));
            map = actions.FindActionMap("WorldMap", true);
            pointer = map.FindAction("Pointer", true);
            zoom = map.FindAction("Zoom", true);
            drag = map.FindAction("Drag", true);
            inspect = map.FindAction("Inspect", true);
            symbols = map.FindAction("ToggleSymbols", true);
            labels = map.FindAction("ToggleLabels", true);
            guide = map.FindAction("ToggleGuide", true);
            cancel = map.FindAction("Cancel", true);
            modes = new[]
            {
                map.FindAction("Political", true), map.FindAction("Physical", true),
                map.FindAction("Ground", true), map.FindAction("Weather", true)
            };
            // Общий ресурс проекта может уже обслуживать другие сцены.
            enabledHere = !map.enabled;
            if (enabledHere) map.Enable();
        }

        public Vector2 Pointer => pointer.ReadValue<Vector2>();
        public float Zoom => zoom.ReadValue<float>();
        public bool DragStarted => drag.WasPressedThisFrame();
        public bool DragHeld => drag.IsPressed();
        public bool InspectHeld => inspect.IsPressed();
        public bool ToggleSymbols => symbols.WasPressedThisFrame();
        public bool ToggleLabels => labels.WasPressedThisFrame();
        public bool ToggleGuide => guide.WasPressedThisFrame();
        public bool Cancel => cancel.WasPressedThisFrame();

        public int? RequestedMode
        {
            get
            {
                for (int i = 0; i < modes.Length; i++)
                    if (modes[i].WasPressedThisFrame()) return i;
                return null;
            }
        }

        public void Dispose()
        {
            if (enabledHere) map.Disable();
        }
    }
}
