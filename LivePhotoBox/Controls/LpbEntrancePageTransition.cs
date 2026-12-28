using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Styling;

namespace LivePhotoBox.Controls;

/// <summary>
/// Crisp Win11 / WinUI 3 EntranceNavigationTransitionInfo equivalent:
/// outgoing view fades quickly (75ms) while incoming view rises subtly (+8px -> 0px) and fades in over 145ms CubicEaseOut.
/// Clears RenderTransform at completion so resting text returns to the layout's pixel alignment.
/// Uses per-visual generation tokens so rapid A -> B -> C switches never allow a cancelled transition's
/// finally block to clobber the replacement transition's Opacity or RenderTransform.
/// </summary>
public sealed class LpbEntrancePageTransition : IPageTransition
{
    private static readonly Easing EntranceEasing = new CubicEaseOut();
    private static readonly IPageTransition EditorFade = new CrossFade(TimeSpan.FromMilliseconds(130));
    private static readonly ConditionalWeakTable<Visual, StrongBox<int>> VisualGenerations = new();

    private static int BumpGeneration(Visual? visual)
    {
        if (visual == null) return 0;
        var box = VisualGenerations.GetOrCreateValue(visual);
        return ++box.Value;
    }

    private static bool IsCurrentOwner(Visual? visual, int token)
    {
        if (visual == null) return false;
        return VisualGenerations.TryGetValue(visual, out var box) && box.Value == token;
    }

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        int fromToken = BumpGeneration(from);
        int toToken = BumpGeneration(to);

        if (!LpbSystemMotion.IsAnimationEnabled)
        {
            if (from != null)
            {
                from.Opacity = 1.0;
                from.RenderTransform = null;
            }
            if (to != null)
            {
                to.Opacity = 1.0;
                to.RenderTransform = null;
            }
            return;
        }

        // Keep the editor's media surface at its final pixel coordinates throughout
        // navigation. The host passes the two page presenters to the transition.
        if (to is ContentPresenter { Child: Views.EditPage } ||
            from is ContentPresenter { Child: Views.EditPage })
        {
            await EditorFade.Start(from, to, forward, cancellationToken);
            return;
        }

        // Hide incoming view immediately before outgoing fade-out starts so the two pages
        // never overlap or flash at Opacity=1.0 during the first 75ms.
        if (from != null)
            from.RenderTransform = null;
        if (to != null)
        {
            to.RenderTransform = null;
            to.Opacity = 0.0;
        }

        try
        {
            if (from != null)
            {
                var fadeOut = new Animation
                {
                    Duration = TimeSpan.FromMilliseconds(75),
                    FillMode = FillMode.Forward,
                    Children =
                    {
                        new KeyFrame
                        {
                            Cue = new Cue(0.0),
                            Setters = { new Setter(Visual.OpacityProperty, 1.0) }
                        },
                        new KeyFrame
                        {
                            Cue = new Cue(1.0),
                            Setters = { new Setter(Visual.OpacityProperty, 0.0) }
                        }
                    }
                };

                try
                {
                    await fadeOut.RunAsync(from, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                // Keep outgoing presenter hidden while incoming view animates in.
                if (IsCurrentOwner(from, fromToken))
                    from.Opacity = 0.0;
            }

            if (to != null && !cancellationToken.IsCancellationRequested && IsCurrentOwner(to, toToken))
            {
                var translate = new TranslateTransform(0, 8);
                to.RenderTransform = translate;
                to.Opacity = 0.0;

                var entrance = new Animation
                {
                    Duration = TimeSpan.FromMilliseconds(145),
                    Easing = EntranceEasing,
                    FillMode = FillMode.Forward,
                    Children =
                    {
                        new KeyFrame
                        {
                            Cue = new Cue(0.0),
                            Setters =
                            {
                                new Setter(Visual.OpacityProperty, 0.0),
                                new Setter(TranslateTransform.YProperty, 8.0)
                            }
                        },
                        new KeyFrame
                        {
                            Cue = new Cue(1.0),
                            Setters =
                            {
                                new Setter(Visual.OpacityProperty, 1.0),
                                new Setter(TranslateTransform.YProperty, 0.0)
                            }
                        }
                    }
                };

                try
                {
                    await entrance.RunAsync(to, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Restored selectively in finally only if still current owner.
                }
            }
        }
        finally
        {
            if (from != null && IsCurrentOwner(from, fromToken))
            {
                from.Opacity = 1.0;
                from.RenderTransform = null;
            }
            if (to != null && IsCurrentOwner(to, toToken))
            {
                to.Opacity = 1.0;
                to.RenderTransform = null;
            }
        }
    }
}
