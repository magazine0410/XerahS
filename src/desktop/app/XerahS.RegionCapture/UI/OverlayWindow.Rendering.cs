#region License Information (GPL v3)

/*
    XerahS - The Avalonia UI implementation of ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ShareX.ImageEditor.Core.Annotations;
using ShareX.ImageEditor.Core.Editor;
using ShareX.ImageEditor.Presentation.Controls;
using ShareX.ImageEditor.Presentation.Rendering;
using SkiaSharp;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using XerahS.Common;
using XerahS.RegionCapture.Services;
using PixelRect = XerahS.RegionCapture.Models.PixelRect;

namespace XerahS.RegionCapture.UI;

public partial class OverlayWindow
{
    #region Invalidation & Rebuild

    private void OnInvalidateRequested()
    {
        if (_suppressInvalidateRequested)
        {
            return;
        }

        // During active drawing we already update a lightweight preview shape in pointer handlers.
        // Rebuilding every annotation control on each move causes visible lag.
        if (_isDrawing && _currentShape != null)
        {
            return;
        }

        if (_selectionInteractionActive && ShouldThrottleSelectionRebuild())
        {
            return;
        }

        _rebuildPending = true;
        if (_rebuildScheduled)
        {
            return;
        }

        _rebuildScheduled = true;
        Dispatcher.UIThread.Post(ProcessPendingRebuild, DispatcherPriority.Render);
    }

    private void OnAnnotationsRestored()
    {
        Dispatcher.UIThread.Post(() =>
        {
            RebuildAnnotationCanvas();
            SyncAnnotationState();
        });
    }

    private void ProcessPendingRebuild()
    {
        if (_rebuildPending)
        {
            _rebuildPending = false;
            RebuildAnnotationCanvas();
            SyncAnnotationState();
        }

        _rebuildScheduled = false;
        if (_rebuildPending)
        {
            _rebuildScheduled = true;
            Dispatcher.UIThread.Post(ProcessPendingRebuild, DispatcherPriority.Render);
        }
    }

    private void RebuildAnnotationCanvas()
    {
        if (_annotationCanvas == null) return;

        // Remove previous persisted visuals
        foreach (var visual in _persistedAnnotationVisuals)
        {
            _annotationCanvas.Children.Remove(visual);
        }
        _persistedAnnotationVisuals.Clear();

        var annotations = _viewModel.EditorCore.Annotations;
        if (annotations.Count > 0)
        {
            double canvasWidth = Width;
            double canvasHeight = Height;
            if (canvasWidth <= 0 || canvasHeight <= 0) return;

            foreach (var annotation in annotations)
            {
                var visual = AnnotationVisualFactory.CreateVisualControl(
                    annotation, AnnotationVisualMode.Persisted);

                if (visual != null)
                {
                    visual.IsHitTestVisible = false;
                    AnnotationVisualFactory.UpdateVisualControl(
                        visual, annotation, AnnotationVisualMode.Persisted,
                        canvasWidth, canvasHeight);

                    if (annotation is BaseEffectAnnotation)
                    {
                        AnnotationEffectVisualUpdater.UpdateEffectVisual(visual, _viewModel.EditorCore.SourceImage);
                    }

                    // Below the shape being drawn and the text box, in drawing order: a later
                    // annotation is drawn over an earlier one.
                    _annotationCanvas.Children.Insert(_persistedAnnotationVisuals.Count, visual);
                    _persistedAnnotationVisuals.Add(visual);
                }
            }
        }

        if (_inlineTextBox != null)
        {
            if (_annotationCanvas.Children.Contains(_inlineTextBox))
            {
                _annotationCanvas.Children.Remove(_inlineTextBox);
            }

            _annotationCanvas.Children.Add(_inlineTextBox);
        }

        UpdateSpotlightOverlay();
        UpdateAnnotationHandles();
        _lastRebuildTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// Draws the Spotlight annotations: SpotlightControl draws nothing itself, and the image editor
    /// darkens (and blurs) everything outside the spotlights with one SpotlightOverlayControl.
    /// The control is in the annotation canvas only while a spotlight exists, under the shapes,
    /// so it is rendered into the capture and a capture without annotations still has no layer.
    /// </summary>
    private void UpdateSpotlightOverlay()
    {
        if (_annotationCanvas == null) return;

        // A spotlight without an area (a click without a drag) would darken the whole screen.
        var spotlights = _viewModel.EditorCore.Annotations
            .OfType<SpotlightAnnotation>()
            .Where(spotlight => spotlight.GetBounds() is { Width: >= 1, Height: >= 1 })
            .ToList();

        if (spotlights.Count == 0)
        {
            if (_spotlightOverlay != null)
            {
                _annotationCanvas.Children.Remove(_spotlightOverlay);
                _spotlightOverlay.Dispose();
                _spotlightOverlay = null;
            }

            return;
        }

        if (_spotlightOverlay == null)
        {
            _spotlightOverlay = new SpotlightOverlayControl { IsHitTestVisible = false, ZIndex = -1 };
            _annotationCanvas.Children.Add(_spotlightOverlay);
        }

        // A canvas does not size its children, and a control without a size is not rendered.
        _spotlightOverlay.Width = Width;
        _spotlightOverlay.Height = Height;
        _spotlightOverlay.UpdateSpotlights(
            spotlights,
            _viewModel.EditorCore.SourceImage,
            (int)Math.Ceiling(Width),
            (int)Math.Ceiling(Height));
    }

    /// <summary>
    /// Draws the resize and rotation nodes of the selected annotation at the positions EditorCore
    /// hit tests, with the image editor's node visuals.
    /// </summary>
    private void UpdateAnnotationHandles()
    {
        if (_annotationHandleCanvas == null) return;

        _annotationHandleCanvas.Children.Clear();

        // The nodes can only be grabbed in annotation mode. The inline text box covers them, and
        // they would be in the way of a shape that is being drawn.
        if (!_captureControl.IsAnnotationMode || _inlineTextBox != null || _isDrawing) return;

        // A freehand stroke has no nodes. As in the image editor, a dashed line along it shows
        // that it is selected.
        if (_viewModel.EditorCore.SelectedAnnotation is FreehandAnnotation freehand)
        {
            AddDashedOutline(() => new Polyline
            {
                Points = freehand.Points.Select(p => new Avalonia.Point(p.X, p.Y)).ToList()
            });
        }
        // Nor has a step: its size follows its font size. The image editor draws a dashed circle
        // 2 px outside it.
        else if (_viewModel.EditorCore.SelectedAnnotation is NumberAnnotation step)
        {
            SKRect bounds = step.GetBounds();
            AddDashedOutline(() =>
            {
                var circle = new Ellipse { Width = bounds.Width + 4, Height = bounds.Height + 4 };
                Canvas.SetLeft(circle, bounds.Left - 2);
                Canvas.SetTop(circle, bounds.Top - 2);
                return circle;
            });
        }

        var handles = _viewModel.EditorCore.GetSelectedAnnotationHandles();
        foreach (var (type, position) in handles)
        {
            if (type == EditorCore.HandleType.Rotate)
            {
                SKPoint topMiddle = handles.First(h => h.Type == EditorCore.HandleType.TopMiddle).Position;
                AddDashedOutline(() => new Line
                {
                    StartPoint = new Avalonia.Point(topMiddle.X, topMiddle.Y),
                    EndPoint = new Avalonia.Point(position.X, position.Y)
                });
            }

            _annotationHandleCanvas.Children.Add(
                SelectionResizeNode.Create(position.X, position.Y, type, Cursor.Default));
        }
    }

    /// <summary>Adds the shape twice, dashed black and white, so it shows on any background.</summary>
    private void AddDashedOutline(Func<Shape> createShape)
    {
        foreach (var (stroke, dashOffset) in new[] { (Brushes.Black, 0.0), (Brushes.White, 3.0) })
        {
            Shape shape = createShape();
            shape.Stroke = stroke;
            shape.StrokeThickness = 1;
            shape.StrokeDashArray = [3, 3];
            shape.StrokeDashOffset = dashOffset;
            _annotationHandleCanvas!.Children.Add(shape);
        }
    }

    private bool ShouldThrottleSelectionRebuild()
    {
        if (_lastRebuildTicks == 0)
        {
            return false;
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - _lastRebuildTicks;
        return elapsedTicks < SelectionDragRebuildIntervalTicks;
    }

    private void SyncAnnotationState()
    {
        bool hasAnnotations = _viewModel.EditorCore.Annotations.Count > 0;
        bool hasSelectedAnnotation = _viewModel.EditorCore.SelectedAnnotation != null;

        _viewModel.HasAnnotations = hasAnnotations;
        _viewModel.HasSelectedAnnotation = hasSelectedAnnotation;
        _viewModel.SelectedAnnotation = _viewModel.EditorCore.SelectedAnnotation;

        bool shouldInvalidateCapture = false;
        if (_captureControl.HasAnnotations != hasAnnotations)
        {
            _captureControl.HasAnnotations = hasAnnotations;
            shouldInvalidateCapture = true;
        }

        if (UpdateAnnotationCanvasHitTesting())
        {
            shouldInvalidateCapture = true;
        }

        if (shouldInvalidateCapture)
        {
            _captureControl.InvalidateVisual();
        }
    }

    #endregion

    #region Annotation Visual Creation

    /// <summary>
    /// Creates a lightweight Avalonia preview shape for visual feedback while drawing.
    /// </summary>
    private Control? CreatePreviewForAnnotation(Annotation annotation)
    {
        var shape = AnnotationVisualFactory.CreateVisualControl(annotation, AnnotationVisualMode.Preview);
        if (shape != null)
        {
            AnnotationVisualFactory.UpdateVisualControl(
                shape,
                annotation,
                AnnotationVisualMode.Preview,
                Width,
                Height);

            if (annotation is BaseEffectAnnotation)
            {
                AnnotationEffectVisualUpdater.UpdateEffectVisual(shape, _viewModel.EditorCore.SourceImage);
            }
        }
        return shape;
    }

    /// <summary>
    /// Updates the preview shape's position and geometry from the annotation's current state.
    /// </summary>
    private void UpdatePreviewFromAnnotation(Control shape, Annotation annotation)
    {
        AnnotationVisualFactory.UpdateVisualControl(
            shape,
            annotation,
            AnnotationVisualMode.Preview,
            Width,
            Height);

        if (annotation is BaseEffectAnnotation)
        {
            AnnotationEffectVisualUpdater.UpdateEffectVisual(shape, _viewModel.EditorCore.SourceImage);
        }
    }

    #endregion

    #region Background Bitmap

    /// <summary>
    /// Crops the full virtual-screen capture to this monitor and scales it to the monitor's logical size.
    /// This keeps effect tool sampling aligned with pointer coordinates on per-monitor overlays.
    /// </summary>
    private static SKBitmap? CreateMonitorLogicalBackgroundBitmap(SKBitmap fullBackground, Models.MonitorInfo monitor)
    {
        if (fullBackground.Width <= 0 || fullBackground.Height <= 0)
        {
            return null;
        }

        var coordinateService = new CoordinateTranslationService();
        var virtualBounds = coordinateService.GetVirtualScreenBounds();

        DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: fullBitmap={fullBackground.Width}x{fullBackground.Height} virtualBounds=({virtualBounds.X:F0},{virtualBounds.Y:F0},{virtualBounds.Width:F0},{virtualBounds.Height:F0}) PhysicalBounds=({monitor.PhysicalBounds.X:F0},{monitor.PhysicalBounds.Y:F0},{monitor.PhysicalBounds.Width:F0},{monitor.PhysicalBounds.Height:F0}) Scale={monitor.ScaleFactor:F4}");

        int sourceX = (int)Math.Round(monitor.PhysicalBounds.X - virtualBounds.X);
        int sourceY = (int)Math.Round(monitor.PhysicalBounds.Y - virtualBounds.Y);
        int sourceWidth = Math.Max(1, (int)Math.Round(monitor.PhysicalBounds.Width));
        int sourceHeight = Math.Max(1, (int)Math.Round(monitor.PhysicalBounds.Height));

        var sourceRect = new SKRectI(sourceX, sourceY, sourceX + sourceWidth, sourceY + sourceHeight);
        DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: physicalSourceRect=({sourceRect.Left},{sourceRect.Top},{sourceRect.Width}x{sourceRect.Height}) before clamp");
        sourceRect.Intersect(new SKRectI(0, 0, fullBackground.Width, fullBackground.Height));
        DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: clampedSourceRect=({sourceRect.Left},{sourceRect.Top},{sourceRect.Width}x{sourceRect.Height}) valid={sourceRect.Width > 0 && sourceRect.Height > 0}");
        if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
        {
            DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: sourceRect empty after clamp — returning null");
            return null;
        }

        var monitorBitmap = new SKBitmap(sourceRect.Width, sourceRect.Height, fullBackground.ColorType, fullBackground.AlphaType);
        if (!fullBackground.ExtractSubset(monitorBitmap, sourceRect))
        {
            using var subsetCanvas = new SKCanvas(monitorBitmap);
            subsetCanvas.DrawBitmap(
                fullBackground,
                sourceRect,
                new SKRect(0, 0, monitorBitmap.Width, monitorBitmap.Height));
        }

        int logicalWidth = Math.Max(1, (int)Math.Round(monitor.PhysicalBounds.Width / monitor.ScaleFactor));
        int logicalHeight = Math.Max(1, (int)Math.Round(monitor.PhysicalBounds.Height / monitor.ScaleFactor));
        DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: extracted={monitorBitmap.Width}x{monitorBitmap.Height} targetLogical={logicalWidth}x{logicalHeight}");
        if (monitorBitmap.Width == logicalWidth && monitorBitmap.Height == logicalHeight)
        {
            DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: no resize needed → {monitorBitmap.Width}x{monitorBitmap.Height}");
            return monitorBitmap;
        }

        var logicalBitmap = monitorBitmap.Resize(
            new SKImageInfo(logicalWidth, logicalHeight),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        if (logicalBitmap != null)
        {
            DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: resized {monitorBitmap.Width}x{monitorBitmap.Height} → {logicalBitmap.Width}x{logicalBitmap.Height}");
            monitorBitmap.Dispose();
            return logicalBitmap;
        }

        DebugHelper.WriteLine($"[BackgroundBitmap] {monitor.DeviceName}: resize failed, returning extracted {monitorBitmap.Width}x{monitorBitmap.Height}");
        return monitorBitmap;
    }

    #endregion
}
