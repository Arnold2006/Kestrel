using System.Runtime.InteropServices;

namespace Kestrel.App;

/// <summary>Plays a Windows system sound for a new incoming message.</summary>
internal static class NotificationSound
{
    private const uint MB_ICONASTERISK = 0x00000040;

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint uType);

    public static void Play()
    {
        try
        {
            MessageBeep(MB_ICONASTERISK);
        }
        catch
        {
            // Sound is optional. A sound error must not stop message delivery.
        }
    }
}
