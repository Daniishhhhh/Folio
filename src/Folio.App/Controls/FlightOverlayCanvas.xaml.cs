using System;
using System.Collections.Generic;
using System.Numerics;
using Folio.Core;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Folio.App.Controls;

public sealed record FlightVisualRequest(
    Guid ScannedFileId,
    UIElement? SourceElement,
    UIElement? TargetElement,
    ImageSource? Thumbnail,
    Action OnAnimationCompleted);

/// <summary>
/// Hit-test-transparent Compositor overlay animating up to <c>N = 12</c> departing
/// thumbnail cards along a cubic Bezier arc with OS reduced-motion enforcement (Task 4.7).
/// </summary>
public sealed partial class FlightOverlayCanvas : UserControl
{
    private static readonly Brush ProxyFrameBorderBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xE2, 0xDD, 0xD5));

    public FlightOverlayCanvas()
    {
        InitializeComponent();
    }

    public void DispatchFlights(IReadOnlyList<FlightVisualRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            return;
        }

        bool animationsEnabled = new UISettings().AnimationsEnabled;
        FlightPlanResult<FlightVisualRequest> partitioned = FlightAnimationLogic.PartitionBatch(requests, animationsEnabled);

        foreach (FlightVisualRequest coalesced in partitioned.CoalescedItems)
        {
            coalesced.OnAnimationCompleted();
        }

        for (int index = 0; index < partitioned.AnimatedItems.Count; index++)
        {
            FlightVisualRequest item = partitioned.AnimatedItems[index];
            if (item.SourceElement is null || item.TargetElement is null)
            {
                item.OnAnimationCompleted();
                continue;
            }

            StartSingleProxyFlight(item, index);
        }
    }

    private void StartSingleProxyFlight(FlightVisualRequest request, int staggerIndex)
    {
        Point startPt = request.SourceElement!.TransformToVisual(FlightCanvas).TransformPoint(new Point(0, 0));
        Point endPt = request.TargetElement!.TransformToVisual(FlightCanvas).TransformPoint(new Point(16, 12));

        var proxyBorder = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Colors.White),
            BorderBrush = ProxyFrameBorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(3),
            IsHitTestVisible = false,
            Child = request.Thumbnail is not null
                ? new Image { Source = request.Thumbnail, Stretch = Stretch.UniformToFill }
                : null,
        };

        Canvas.SetLeft(proxyBorder, 0);
        Canvas.SetTop(proxyBorder, 0);
        FlightCanvas.Children.Add(proxyBorder);

        Visual proxyVisual = ElementCompositionPreview.GetElementVisual(proxyBorder);
        Compositor compositor = proxyVisual.Compositor;

        var startVec = new Vector2((float)startPt.X, (float)startPt.Y);
        var endVec = new Vector2((float)endPt.X, (float)endPt.Y);
        proxyVisual.Offset = new Vector3(startVec.X, startVec.Y, 0.0f);

        CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0.0f),
            new Vector2(0.2f, 1.0f));

        TimeSpan duration = TimeSpan.FromMilliseconds(FlightAnimationLogic.FlightDurationMilliseconds);
        TimeSpan delay = TimeSpan.FromMilliseconds(staggerIndex * FlightAnimationLogic.StaggerMilliseconds);

        Vector3KeyFrameAnimation offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.Duration = duration;
        offsetAnim.DelayTime = delay;
        offsetAnim.InsertKeyFrame(0.0f, FlightAnimationLogic.EvaluateCurvedPathPoint(startVec, endVec, 0.0f));
        offsetAnim.InsertKeyFrame(0.33f, FlightAnimationLogic.EvaluateCurvedPathPoint(startVec, endVec, 0.33f));
        offsetAnim.InsertKeyFrame(0.66f, FlightAnimationLogic.EvaluateCurvedPathPoint(startVec, endVec, 0.66f));
        offsetAnim.InsertKeyFrame(1.0f, FlightAnimationLogic.EvaluateCurvedPathPoint(startVec, endVec, 1.0f), ease);

        Vector3KeyFrameAnimation scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = duration;
        scaleAnim.DelayTime = delay;
        scaleAnim.InsertKeyFrame(0.0f, Vector3.One);
        scaleAnim.InsertKeyFrame(1.0f, new Vector3(0.38f, 0.38f, 1.0f), ease);

        ScalarKeyFrameAnimation opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.Duration = duration;
        opacityAnim.DelayTime = delay;
        opacityAnim.InsertKeyFrame(0.0f, 1.0f);
        opacityAnim.InsertKeyFrame(1.0f, 0.85f, ease);

        CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            DispatcherQueue.TryEnqueue(() =>
            {
                FlightCanvas.Children.Remove(proxyBorder);
                request.OnAnimationCompleted();
            });
        };

        proxyVisual.StartAnimation(nameof(Visual.Offset), offsetAnim);
        proxyVisual.StartAnimation(nameof(Visual.Scale), scaleAnim);
        proxyVisual.StartAnimation(nameof(Visual.Opacity), opacityAnim);
        batch.End();
    }
}
