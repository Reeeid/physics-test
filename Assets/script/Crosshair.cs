using UnityEngine;
using ChaosHotel.Physics.Grab;

// Cameraに付ける。画面中央に照準を表示し、Grabberが掴める物を狙っている時は色を変える
public class Crosshair : MonoBehaviour
{
    public Grabber grabber;
    public Color normalColor = Color.white;
    public Color aimColor = Color.green;
    public float size = 6f;

    void Awake()
    {
        if (grabber == null) grabber = GetComponent<Grabber>();
    }

    void OnGUI()
    {
        float cx = Screen.width / 2f;
        float cy = Screen.height / 2f;

        GUI.color = grabber != null && grabber.IsAimingAtGrabbable ? aimColor : normalColor;
        GUI.DrawTexture(new Rect(cx - size / 2f, cy - size / 2f, size, size), Texture2D.whiteTexture);
    }
}
