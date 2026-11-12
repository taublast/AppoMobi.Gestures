namespace AppoMobi.Gestures;

/// <summary>
/// DTO matching the object sent by canvasGestures.js OnCanvasWheel call.
/// </summary>
public class BlazorWheelArgs
{
    public float OffsetX { get; set; }
    public float OffsetY { get; set; }
    public float DeltaY { get; set; }
    public int Buttons { get; set; }

    /// <summary>Ctrl or Cmd was held, or a touchpad pinch (the browser sets ctrlKey on it).</summary>
    public bool Zoom { get; set; }
}
