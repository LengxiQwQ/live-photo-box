using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 100% localized context menu builders for Video clips, Audio clips, and FrameGrid cards.
/// </summary>
public partial class EditTimelineControl
{
    private void OnVideoClipContextMenuRequested(ProjectedVideoClip clip, long clickEffectiveUs, Point canvasPos)
    {
        if (_vm == null) return;
        var menu = new MenuFlyout();

        menu.Items.Add(new MenuItem
        {
            Header = _vm.SetCoverButtonLabel,
            Command = _vm.ExtractCurrentFrameAsCoverCommand,
            IsEnabled = _vm.CanMarkSelectedFrameAsCover
        });
        if (_vm.HasEffectiveCoverPhoto)
        {
            menu.Items.Add(new MenuItem
            {
                Header = _vm.SetCoverPositionLabel,
                Command = _vm.MatchCoverToPlayheadCommand,
                IsEnabled = _vm.CanSetCoverPosition
            });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxSplitClip"),
            Command = _vm.SplitAtPlayheadCommand,
            IsEnabled = _vm.CanSplitAtPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxTrimStart"),
            Command = _vm.TrimClipStartToPlayheadCommand,
            IsEnabled = _vm.CanTrimClipStartToPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxTrimEnd"),
            Command = _vm.TrimClipEndToPlayheadCommand,
            IsEnabled = _vm.CanTrimClipEndToPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxRippleDeleteClip"),
            Command = _vm.DeleteSelectedClipCommand,
            IsEnabled = _vm.CanDeleteSelectedClip
        });

        if (_vm.CanToggleMuteSelectedAudioClip)
        {
            menu.Items.Add(new MenuItem
            {
                Header = ResourceService.GetString(
                    _vm.IsTargetAudioClipMuted ? "EditTimeline_CtxUnmuteClipAudio" : "EditTimeline_CtxMuteClipAudio"),
                Command = _vm.ToggleMuteSelectedAudioClipCommand
            });
        }

        if (_vm.CanToggleAudioLink || _vm.HasEditableTimelineAudio)
        {
            menu.Items.Add(new MenuItem
            {
                Header = ResourceService.GetString(
                    _vm.CanUnlinkSound ? "EditTimeline_CtxAudioUnlink" : "EditTimeline_CtxAudioLink"),
                Command = _vm.ToggleAudioLinkCommand,
                IsEnabled = _vm.CanToggleAudioLink
            });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxInsertFreezeClip"),
            Command = _vm.InsertFreezeFrameClipAtPlayheadCommand,
            IsEnabled = _vm.HasTimelineFrames
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxInsertImageClip"),
            Command = _vm.InsertExternalImageClipAtPlayheadCommand,
            IsEnabled = _vm.HasTimelineFrames
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxSpliceVideoClip"),
            Command = _vm.InsertExternalVideoClipAtPlayheadCommand,
            IsEnabled = _vm.HasTimelineFrames
        });

        if (_vm.HasModifiedTimelineClips)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = _vm.ResetTimelineLabel,
                Command = _vm.ResetAllTimelineClipsCommand
            });
        }

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }

    private void OnAudioClipContextMenuRequested(ProjectedAudioClip clip, long clickEffectiveUs, Point canvasPos)
    {
        if (_vm == null) return;
        var menu = new MenuFlyout();

        if (!clip.Clip.IsSilenceSpacer)
        {
            var adjustVolume = new MenuItem
            {
                Header = ResourceService.GetString("EditTimeline_CtxAudioAdjustVolume"),
                IsEnabled = _vm.HasEditableTimelineAudio && !_vm.DraftRemoveAudio
            };
            adjustVolume.Click += (_, _) =>
            {
                _vm?.SelectAudioClip(clip.Clip.ClipId);
                menu.Hide();
                Dispatcher.UIThread.Post(() =>
                {
                    if (_vm?.TimelineVolumeClipId == clip.Clip.ClipId &&
                        _vm.CanAdjustTimelineVolume && TimelineVolumeButton.Flyout is { } flyout)
                    {
                        flyout.ShowAt(TimelineVolumeButton);
                    }
                });
            };
            menu.Items.Add(adjustVolume);

            menu.Items.Add(new MenuItem
            {
                Header = ResourceService.GetString(
                    clip.Clip.IsMuted ? "EditTimeline_CtxAudioUnmute" : "EditTimeline_CtxAudioMute"),
                Command = _vm.ToggleMuteSelectedAudioClipCommand,
                IsEnabled = _vm.CanToggleMuteSelectedAudioClip
            });
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxAudioSplit"),
            Command = _vm.SplitAudioClipAtPlayheadCommand,
            IsEnabled = _vm.CanSplitAudioClipAtPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxAudioRippleDelete"),
            Command = _vm.DeleteSelectedAudioClipCommand,
            IsEnabled = _vm.CanDeleteSelectedAudioClip
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString(
                _vm.CanUnlinkSound || clip.Clip.LinkedVideoClipId.HasValue
                    ? "EditTimeline_CtxAudioUnlink"
                    : "EditTimeline_CtxAudioLink"),
            Command = _vm.ToggleAudioLinkCommand,
            IsEnabled = _vm.CanToggleAudioLink
        });

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }

    private void OnFrameGridContextMenuRequested(int sliceIndex, Point canvasPos)
    {
        if (_vm == null) return;
        var menu = new MenuFlyout();

        menu.Items.Add(new MenuItem
        {
            Header = _vm.SetCoverButtonLabel,
            Command = _vm.ExtractCurrentFrameAsCoverCommand,
            IsEnabled = _vm.CanMarkSelectedFrameAsCover
        });
        if (_vm.HasEffectiveCoverPhoto)
        {
            menu.Items.Add(new MenuItem
            {
                Header = _vm.SetCoverPositionLabel,
                Command = _vm.MatchCoverToPlayheadCommand,
                IsEnabled = _vm.CanSetCoverPosition
            });
        }

        var timing = new MenuItem { Header = _vm.FrameTimeLabel + "…" };
        timing.Click += (_, _) => Dispatcher.UIThread.Post(ShowHoldFlyout);
        menu.Items.Add(timing);

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxFrameReplaceImage"),
            Command = _vm.ReplaceSelectedFrameWithImageCommand,
            IsEnabled = _vm.CanReplaceSelectedFrame
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxFrameRevertReplace"),
            Command = _vm.RevertExternalFrameEditCommand,
            IsEnabled = _vm.CanRevertCurrentFrameReplacement
        });

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_CtxFrameInsertImage"),
            Command = _vm.InsertExternalImageAfterSelectedFrameCommand,
            IsEnabled = _vm.HasTimelineFrames
        });
        menu.Items.Add(new MenuItem
        {
            Header = _vm.HasMultiFrameSliceSelection
                ? ResourceService.Format("EditTimeline_CtxFrameDeleteMultiFmt", _vm.SelectedFrameSliceIndices.Count)
                : ResourceService.GetString("EditTimeline_CtxFrameDeleteSingle"),
            Command = _vm.DeleteSelectedFrameSlicesCommand,
            IsEnabled = _vm.CanDeleteSelectedFrameSlices
        });
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditTimeline_DuplicateFrame"),
            Command = _vm.DuplicateSelectedFrameCommand,
            IsEnabled = !_vm.HasMultiFrameSliceSelection
        });
        if (_vm.CanSwapSelectedFrames)
        {
            menu.Items.Add(new MenuItem
            {
                Header = ResourceService.GetString("EditTimeline_SwapTwoFrames"),
                Command = _vm.SwapSelectedFramesCommand
            });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString(
                _vm.HasMultiFrameSliceSelection ? "EditPage_ExportSelectedFrames" : "EditPage_ExportFrame.Text"),
            Command = _vm.HasMultiFrameSliceSelection ? _vm.ExportAllFramesCommand : _vm.ExportCurrentFrameCommand,
            IsEnabled = _vm.HasMultiFrameSliceSelection ? _vm.CanExportMultiFrame : _vm.CanExportCurrentFrame
        });

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }
}
