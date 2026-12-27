using System;
using System.Runtime.InteropServices;
using LibVLCSharp;

// VLC 4 nightlies share a SONAME across incompatible callback tables. Compare
// the Unity binding's actual native layout with the installed SDK. Creating a
// Unity MediaPlayer would require a running graphics device on this runner.
var table = typeof(MediaPlayer).Assembly.GetType(
    "LibVLCSharp.MediaPlayerCallbacks+NativeCallbacks", throwOnError: true)!;
int Offset(string name) => Marshal.OffsetOf(table, name).ToInt32();
var actual = new[]
{
    Marshal.SizeOf(table), Offset("OnRateChanged"), Offset("OnPositionChanged"),
    Offset("OnLengthChanged"), Offset("OnTrackListChanged")
};
var managed = string.Join(" ", actual);
var native = Console.ReadLine();
if (managed != native)
    throw new InvalidOperationException($"VLC callback size and offsets differ. SDK [{native}], binding [{managed}].");
Console.WriteLine($"VLC callback layout matches the native SDK [{managed}].");
