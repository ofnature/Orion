using System;
using System.Collections.Generic;
using Dalamud.Plugin;
using Orion.Services.Farm;

namespace Orion.Services.Ipc;

/// <summary>
/// What Orion offers other plugins. Extend-only.
/// <list type="bullet">
/// <item><c>Orion.IsBusy</c> (returns bool): true while a run is driving the character. Daedalus
/// polls it and fights for Orion while it is true; that gate is the whole contract between the two.</item>
/// <item><c>Orion.Hunt.IsDrop</c> (uint item id, returns bool): a mob is known to drop the item.</item>
/// <item><c>Orion.Hunt.WhyNot</c> (uint item id, returns string): why this character cannot hunt it
/// now, or empty when it can.</item>
/// <item><c>Orion.Hunt.Start</c> (uint item id, int count, returns string): hunt until the bags hold
/// the count, on the highest combat class with a gearset. Empty when it started, else why not.</item>
/// <item><c>Orion.Hunt.IsRunning</c> (returns bool): a hunt started through the gate is going, its
/// last fight included. The caller judges the outcome from the bags.</item>
/// <item><c>Orion.Hunt.Status</c> (returns string): what it is doing; once over, why it stopped short.</item>
/// <item><c>Orion.Hunt.Stop</c>: stop that hunt. A run the player started is left alone.</item>
/// </list>
/// Framework thread only.
/// </summary>
public sealed class OrionIpc : IDisposable
{
    private readonly List<Action> _unregister = [];

    public OrionIpc(IDalamudPluginInterface pluginInterface, Func<bool> isBusy, HuntRequest hunt)
    {
        var busy = pluginInterface.GetIpcProvider<bool>("Orion.IsBusy");
        busy.RegisterFunc(() =>
        {
            // Never throws into a caller's poll: a failure reads as idle.
            try { return isBusy(); }
            catch { return false; }
        });
        _unregister.Add(busy.UnregisterFunc);

        var isDrop = pluginInterface.GetIpcProvider<uint, bool>("Orion.Hunt.IsDrop");
        isDrop.RegisterFunc(hunt.IsDrop);
        _unregister.Add(isDrop.UnregisterFunc);

        var whyNot = pluginInterface.GetIpcProvider<uint, string>("Orion.Hunt.WhyNot");
        whyNot.RegisterFunc(item => hunt.WhyNot(item) ?? string.Empty);
        _unregister.Add(whyNot.UnregisterFunc);

        var start = pluginInterface.GetIpcProvider<uint, int, string>("Orion.Hunt.Start");
        start.RegisterFunc((item, count) => hunt.Start(item, count) ?? string.Empty);
        _unregister.Add(start.UnregisterFunc);

        var isRunning = pluginInterface.GetIpcProvider<bool>("Orion.Hunt.IsRunning");
        isRunning.RegisterFunc(() => hunt.IsRunning);
        _unregister.Add(isRunning.UnregisterFunc);

        var status = pluginInterface.GetIpcProvider<string>("Orion.Hunt.Status");
        status.RegisterFunc(() => hunt.Status);
        _unregister.Add(status.UnregisterFunc);

        var stop = pluginInterface.GetIpcProvider<object?>("Orion.Hunt.Stop");
        stop.RegisterAction(() => hunt.Stop("stopped by the plugin that asked for it"));
        _unregister.Add(stop.UnregisterAction);
    }

    public void Dispose()
    {
        foreach (var unregister in _unregister)
            unregister();
    }
}
