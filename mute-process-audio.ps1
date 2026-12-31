# Mutes the audio session of a given process via Windows Core Audio COM.
# Usage: .\mute-process-audio.ps1 -TargetPid <pid> [-WaitSeconds <n>]
param(
    [Parameter(Mandatory = $true)][int]$TargetPid,
    [int]$WaitSeconds = 12
)

$src = @'
using System;
using System.Runtime.InteropServices;

public static class ProcessMuter
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int streamFlags, out IntPtr audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 sessionControl);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName(string name, IntPtr ctx);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath(string path, IntPtr ctx);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(Guid param, IntPtr ctx);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr listener);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr listener);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id2);
        [PreserveSig] int GetProcessId(out int processId);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreferences(int optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, IntPtr ctx);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, IntPtr ctx);
        [PreserveSig] int GetMute(out int mute);
    }

    private static object QueryInterface(object obj, Type iface)
    {
        return Marshal.GetTypedObjectForIUnknown(Marshal.GetIUnknownForObject(obj), iface);
    }

    public static string MuteProcess(int targetPid)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        IMMDevice device;
        int hr = enumerator.GetDefaultAudioEndpoint(0, 1, out device);
        if (hr != 0 || device == null) return "ERR no-default-device hr=" + hr;

        var iid = typeof(IAudioSessionManager2).GUID;
        object mgrObj;
        hr = device.Activate(ref iid, 23, IntPtr.Zero, out mgrObj);
        if (hr != 0 || mgrObj == null) return "ERR activate-session-manager hr=" + hr;
        var mgr = (IAudioSessionManager2)mgrObj;

        IAudioSessionEnumerator sessionEnum;
        hr = mgr.GetSessionEnumerator(out sessionEnum);
        if (hr != 0 || sessionEnum == null) return "ERR no-session-enumerator hr=" + hr;

        int count;
        sessionEnum.GetCount(out count);
        for (int i = 0; i < count; i++)
        {
            IAudioSessionControl2 control2;
            if (sessionEnum.GetSession(i, out control2) != 0 || control2 == null) continue;
            int state;
            control2.GetState(out state);
            int pid;
            if (control2.GetProcessId(out pid) != 0 || pid != targetPid) continue;

            var volume = (ISimpleAudioVolume)control2;
            int muteHr = volume.SetMute(1, IntPtr.Zero);
            int verifyMute;
            volume.GetMute(out verifyMute);
            return "MUTED pid=" + pid + " state=" + state + " setMuteHr=" + muteHr + " verifiedMute=" + verifyMute;
        }
        return "NONE sessions=" + count;
    }
}
'@

Add-Type -TypeDefinition $src -Language CSharp

$deadline = (Get-Date).AddSeconds($WaitSeconds)
do {
    $result = [ProcessMuter]::MuteProcess($TargetPid)
    if ($result -like "MUTED*") { Write-Output $result; exit 0 }
    Start-Sleep -Seconds 2
} while ((Get-Date) -lt $deadline)

Write-Output "FAILED $result"
exit 1