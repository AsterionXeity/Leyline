using System.Collections.Concurrent;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Leyline.Services;

namespace Leyline.Audio;

/// <summary>A program's sound on a playback device (Windows keeps it for a while after the program went quiet).</summary>
public readonly record struct AppSession(uint ProcessId, string DeviceId, bool IsActive);

/// <summary>
/// Decides which processes a channel without a device of its own records: its apps, but none whose sound (or that of
/// something it started) already goes into a Leyline cable, as it would be in the mixes twice.
/// </summary>
public sealed class AppRecordingPlan(IReadOnlyCollection<string> appNames)
{
    // Where each app last played. A quiet app keeps its place: an old session on another device says nothing about
    // where it plays next, and changing over on every pause would cut the start of its sound.
    private readonly Dictionary<uint, List<AppSession>> _lastPlayed = new();

    /// <summary>
    /// The processes to record now, and the devices they play on themselves. Call it again to follow apps that start,
    /// close or move to another device.
    /// </summary>
    public (List<uint> ToRecord, HashSet<string> PlayingOn, bool IsAnyRunning) Next(
        ProcessTree processes, IReadOnlyCollection<AppSession> sessions, string? defaultDeviceId, Func<string, bool> isCable)
    {
        var running = appNames.SelectMany(processes.Find).Distinct().ToList();
        foreach (uint closed in _lastPlayed.Keys.Except(running).ToList())
            _lastPlayed.Remove(closed);

        var devices = new Dictionary<uint, HashSet<string>>();
        var expected = new HashSet<uint>();   // the apps that have no sound anywhere yet
        foreach (uint app in running)
        {
            var own = sessions.Where(s => processes.IsPartOf(s.ProcessId, app)).ToList();
            var playing = own.Where(s => s.IsActive).ToList();
            if (playing.Count == 0 && _lastPlayed.TryGetValue(app, out var last))
                playing = last.Where(s => processes.IsRunning(s.ProcessId)).ToList();   // not a launcher's closed game
            _lastPlayed[app] = playing;

            var on = (playing.Count > 0 ? playing : own).Select(s => s.DeviceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (on.Count == 0)
            {
                expected.Add(app);
                if (defaultDeviceId != null)
                    on.Add(defaultDeviceId);   // where it will play
            }
            devices[app] = on;
        }

        var toRecord = processes.WithoutDescendants(running.Where(app => !devices[app].Any(isCable)).ToList());
        // The channel's apps share its sends: one that has made no sound yet must not silence the others
        var playingOn = toRecord.Where(app => toRecord.Count == 1 || !expected.Contains(app)).SelectMany(app => devices[app]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (toRecord, playingOn, running.Count > 0);
    }

    /// <summary>Asks Windows where apps play. Slow (its audio service answers for every device): not on the UI thread.</summary>
    public static (List<AppSession> Sessions, string? DefaultDeviceId) ReadSessions()
    {
        var found = new List<AppSession>();
        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                string id = device.ID;
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (session.State != AudioSessionState.AudioSessionStateExpired && session.GetProcessID is var pid && pid != 0)
                            found.Add(new AppSession(pid, id, session.State == AudioSessionState.AudioSessionStateActive));
                    }
                }
                catch when (!IsLeylineDevice(id))
                {
                    // A broken device doesn't hold up the rest. Without a cable's answer, though, its apps would be
                    // recorded twice: the whole check fails then.
                }
            }
        }

        if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            return (found, null);
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return (found, defaultDevice.ID);
    }

    private static readonly ConcurrentDictionary<string, bool> CableIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a playback device is one of Leyline's. Remembered, as reading a name takes up to 85 ms.</summary>
    public static bool IsLeylineDevice(string deviceId) => CableIds.GetOrAdd(deviceId, id =>
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(id);
        return device.FriendlyName.Contains(LeylineDriverService.DeviceName, StringComparison.OrdinalIgnoreCase);
    });
}
