using UnityEngine;
using UnityEngine.InputSystem;

[DisallowMultipleComponent]
[RequireComponent(typeof(Camera))]
public sealed class EarthOrbitCamera : MonoBehaviour
{
    [SerializeField] private MeshCollider globe;
    [SerializeField, Min(0.01f)] private float minimumAltitudeInRadii = 0.065f;
    [SerializeField, Min(0.1f)] private float maximumAltitudeInRadii = 3.5f;
    [SerializeField, Range(0.01f, 0.5f)] private float zoomFractionPerNotch = 0.18f;

    private const float LatitudeLimit = 89f;
    private Camera view;
    private float surfaceRadius;
    private float altitude;
    private float targetAltitude;
    private float pitch;
    private float yaw;
    private bool dragging;
    private bool hasZoomAnchor;
    private Vector3 zoomAnchor;
    private Vector2 zoomPixel;
    private Vector2 previousPointer;

    private void OnEnable()
    {
        view = GetComponent<Camera>();
        if (!globe || !globe.sharedMesh)
        {
            Debug.LogError("Assign the globe's MeshCollider to the orbit camera.", this);
            enabled = false;
            return;
        }

        // The highest mountain can lie between the axes of the mesh bounds.
        Mesh mesh = globe.sharedMesh;
        Vector3 scale = globe.transform.lossyScale;
        float radiusSquared = 0f;
        if (mesh.isReadable)
        {
            foreach (Vector3 vertex in mesh.vertices)
                radiusSquared = Mathf.Max(radiusSquared, Vector3.Scale(vertex, scale).sqrMagnitude);
        }
        else
        {
            radiusSquared = Vector3.Scale(mesh.bounds.extents, scale).sqrMagnitude;
        }
        surfaceRadius = Mathf.Sqrt(radiusSquared);
        Vector3 offset = Quaternion.Inverse(globe.transform.rotation) * (transform.position - globe.transform.position);
        pitch = Mathf.Clamp(Mathf.Asin(offset.normalized.y) * Mathf.Rad2Deg, -LatitudeLimit, LatitudeLimit);
        yaw = Mathf.Atan2(-offset.x, -offset.z) * Mathf.Rad2Deg;
        altitude = targetAltitude = ClampAltitude(offset.magnitude - surfaceRadius);
        dragging = hasZoomAnchor = false;
    }

    private float ClampAltitude(float value)
    {
        float minimum = Mathf.Max(view.nearClipPlane * 2f, surfaceRadius * minimumAltitudeInRadii);
        return Mathf.Clamp(value, minimum, Mathf.Max(minimum, surfaceRadius * maximumAltitudeInRadii));
    }

    private void LateUpdate()
    {
        Mouse mouse = Mouse.current;
        Vector2 movement = Vector2.zero;
        if (mouse != null)
        {
            Vector2 pointer = mouse.position.ReadValue();
            bool insideView = view.pixelRect.Contains(pointer);
            bool pressed = mouse.leftButton.isPressed || mouse.middleButton.isPressed;
            if (!pressed)
                dragging = false;
            if (insideView && !dragging && (mouse.leftButton.wasPressedThisFrame || mouse.middleButton.wasPressedThisFrame))
            {
                dragging = pressed;
                previousPointer = pointer;
                hasZoomAnchor = false;
            }
            if (dragging)
            {
                movement = pointer - previousPointer;
                previousPointer = pointer;
            }

            float wheel = mouse.scroll.ReadValue().y;
            if (insideView && wheel != 0f)
            {
                bool scrollIn = wheel > 0f;
                if (scrollIn && !dragging)
                    PickZoomAnchor(pointer);
                else
                    hasZoomAnchor = false;

                // On reversal, start from the visible altitude instead of finishing the previous zoom.
                float fromAltitude = scrollIn ? Mathf.Min(altitude, targetAltitude) : Mathf.Max(altitude, targetAltitude);
                targetAltitude = ClampAltitude(fromAltitude * Mathf.Pow(1f - zoomFractionPerNotch, wheel));
            }
        }

        bool zoomingIn = targetAltitude < altitude;
        altitude = Mathf.Lerp(altitude, targetAltitude, 1f - Mathf.Exp(-16f * Time.unscaledDeltaTime));
        if (Mathf.Abs(altitude - targetAltitude) < surfaceRadius * 0.00001f)
            altitude = targetAltitude;

        if (dragging && movement != Vector2.zero)
        {
            // Use the map scale at the centre of the view for the entire drag, including past the limb.
            float degreesPerPixel = 2f * Mathf.Tan(view.fieldOfView * 0.5f * Mathf.Deg2Rad)
                * altitude / (surfaceRadius * Mathf.Max(1, view.pixelHeight)) * Mathf.Rad2Deg;
            float parallel = Mathf.Max(0.15f, Mathf.Cos(pitch * Mathf.Deg2Rad));
            yaw += movement.x * degreesPerPixel / parallel;
            pitch = Mathf.Clamp(pitch - movement.y * degreesPerPixel, -LatitudeLimit, LatitudeLimit);
        }
        else if (!dragging && zoomingIn && hasZoomAnchor)
            hasZoomAnchor = AlignZoomAnchor();

        yaw = Mathf.DeltaAngle(0f, yaw);
        Quaternion orbit = globe.transform.rotation * Quaternion.Euler(pitch, yaw, 0f);
        transform.SetPositionAndRotation(globe.transform.position + orbit * (Vector3.back * (surfaceRadius + altitude)), orbit);
    }

    private void PickZoomAnchor(Vector2 pointer)
    {
        zoomPixel = pointer;
        hasZoomAnchor = globe.Raycast(view.ScreenPointToRay(pointer), out RaycastHit hit, Mathf.Infinity);
        if (hasZoomAnchor)
            zoomAnchor = Quaternion.Inverse(globe.transform.rotation) * (hit.point - globe.transform.position);
    }

    private bool AlignZoomAnchor()
    {
        // Keep the landmark under the wheel cursor as the camera distance changes.
        Vector3 ray = transform.InverseTransformDirection(view.ScreenPointToRay(zoomPixel).direction);
        float distance = surfaceRadius + altitude;
        float discriminant = zoomAnchor.sqrMagnitude - distance * distance * (ray.x * ray.x + ray.y * ray.y);
        if (discriminant < 0f)
            return false;
        Vector3 hit = Vector3.back * distance + ray * (distance * ray.z - Mathf.Sqrt(discriminant));

        // Pitch sets the landmark's north coordinate. Yaw then matches its longitude without introducing roll.
        float meridianRadius = Mathf.Sqrt(hit.y * hit.y + hit.z * hit.z);
        float horizontalSquared = zoomAnchor.x * zoomAnchor.x + zoomAnchor.z * zoomAnchor.z;
        if (meridianRadius < Mathf.Abs(zoomAnchor.y) || horizontalSquared < zoomAnchor.sqrMagnitude * 0.00000001f)
            return false;
        float phase = Mathf.Atan2(hit.y, -hit.z) * Mathf.Rad2Deg;
        float angle = Mathf.Asin(Mathf.Clamp(zoomAnchor.y / meridianRadius, -1f, 1f)) * Mathf.Rad2Deg;
        float anchorBearing = Mathf.Atan2(zoomAnchor.x, zoomAnchor.z) * Mathf.Rad2Deg;
        Vector2 first = AnchorAngles(hit, angle - phase, anchorBearing);
        Vector2 second = AnchorAngles(hit, 180f - angle - phase, anchorBearing);
        // Near a pole both solutions can have the same pitch but face opposite meridians.
        Quaternion current = Quaternion.Euler(pitch, yaw, 0f);
        float firstTurn = Quaternion.Angle(current, Quaternion.Euler(first.x, first.y, 0f));
        float secondTurn = Quaternion.Angle(current, Quaternion.Euler(second.x, second.y, 0f));
        Vector2 next = firstTurn <= secondTurn ? first : second;
        if (Mathf.Abs(next.x) > LatitudeLimit)
            return false;
        pitch = next.x;
        yaw = next.y;
        return true;
    }

    private static Vector2 AnchorAngles(Vector3 hit, float tilt, float anchorBearing)
    {
        Vector3 tilted = Quaternion.Euler(tilt, 0f, 0f) * hit;
        float bearing = Mathf.Atan2(tilted.x, tilted.z) * Mathf.Rad2Deg;
        return new Vector2(Mathf.DeltaAngle(0f, tilt), anchorBearing - bearing);
    }

    private void OnApplicationFocus(bool focused)
    {
        if (!focused)
            dragging = hasZoomAnchor = false;
    }
}
