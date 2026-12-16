using System;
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
/// </summary>
public sealed class LpbEntrancePageTransition : IPageTransition
{
    private static readonly Easing EntranceEasing = new CubicEaseOut();
    private static readonly IPageTransition EditorFade = new CrossFade(TimeSpan.FromMilliseconds(130));

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        // Keep the editor's media surface at its final pixel coordinates throughout
        // navigation. The host passes the two page presenters to the transition.
        if (to is ContentPresenter { Child: Views.EditPage } ||
            from is ContentPresenter { Child: Views.EditPage })
        {
            await EditorFade.Start(from, to, forward, cancellationToken);
            return;
        }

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
                from.Opacity = 1.0;
                return;
            }
            finally
            {
                from.Opacity = 1.0;
            }
        }

        if (to != null && !cancellationToken.IsCancellationRequested)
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
                // Restored in finally
            }
            finally
            {
                to.Opacity = 1.0;
                to.RenderTransform = null;
            }
        }
    }
}
