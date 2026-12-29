using Leyline.Models;
using Microsoft.UI.Xaml;

namespace Leyline.Views;

/// <summary>The effects page (FxRackView): opening it on a chain and keeping up with the channels.</summary>
public sealed partial class MainWindow
{
    private int _viewBeforeFx;   // where the page's X goes back to
    private bool _fxShown;
    private bool _fxTargetsQueued;

    private void InitFx()
    {
        FxRack.Attach(_vm, _hwnd, () => _appWindow?.IsVisible == true && FullModeRootGrid.Visibility == Visibility.Visible);
        FxRack.CloseRequested += () => SelectMainView(_viewBeforeFx);
        FxRack.AddFolderRequested += AddVstFolder;
        // Queued: importing a backup empties the list and fills it again with new channels
        _vm.Channels.CollectionChanged += (_, _) =>
        {
            if (!_fxShown || _fxTargetsQueued)
                return;
            _fxTargetsQueued = DispatcherQueue.TryEnqueue(() =>
            {
                _fxTargetsQueued = false;
                if (_fxShown)
                    FxRack.Show(FxTargets(), null);
            });
        };
    }

    /// <summary>Opens the effects page on a chain (null: the one it showed last).</summary>
    private void OpenFxRack(FxChainModel? chain)
    {
        ChannelIconFlyout.Hide();
        _vm.IsChannelConfigModalOpen = false;
        _vm.IsSettingsOpen = false;
        SelectMainView(2, chain);
    }

    private void ShowFx(bool show, FxChainModel? chain)
    {
        _fxShown = show;
        FxRack.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
            FxRack.Show(FxTargets(), chain);
        else
            FxRack.Hide();
    }

    /// <summary>What the page's channel picker lists: every channel on the mixer plus the two masters.</summary>
    private List<FxRackTarget> FxTargets()
    {
        var targets = new List<FxRackTarget>();
        foreach (var ch in _vm.Channels)
        {
            string id = ch.Id;
            targets.Add(new FxRackTarget(ch.Name, ch.Fx, () => _vm.Engine.GetChannelProcessor(id)?.DspProcessor, ch));
        }
        targets.Add(new FxRackTarget("Personal Mix master", _vm.Config.MonitorMasterFx, () => _vm.Engine.MonitorMasterDsp));
        targets.Add(new FxRackTarget("Stream mix master", _vm.Config.StreamMasterFx, () => _vm.Engine.StreamMasterDsp));
        return targets;
    }
}
