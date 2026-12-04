using Microsoft.Maui;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Grid = Microsoft.UI.Xaml.Controls.Grid;
using HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment;
using SolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;
using VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The view of a <see cref="PlayReadyMediaPlayer"/>: the video, a <see cref="SwapChainPanel"/> that shows the native media
/// engine's swap chain, and the transport controls over it. The panel is part of the XAML tree, so XAML draws over it,
/// clips it and moves it with the page.
/// </summary>
sealed partial class PlayReadyVideoView : Grid
{
	readonly Viewbox videoBox;
	readonly SwapChainPanel videoPanel;
	ulong swapChainHandle;

	public PlayReadyVideoView(DrmTransportOverlay transportControls)
	{
		transportControls.HorizontalAlignment = HorizontalAlignment.Stretch;
		transportControls.VerticalAlignment = VerticalAlignment.Stretch;

		// The panel shows the swap chain at one swap chain pixel per DIP, so it gets the video's natural size (SetVideoSize)
		// and the Viewbox scales it to the view, like the Stretch of MediaPlayerElement
		videoPanel = new SwapChainPanel();
		videoBox = new Viewbox
		{
			Child = videoPanel,
			Stretch = Stretch.Uniform,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Visibility = Visibility.Collapsed,
		};

		Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
		Children.Add(videoBox);
		Children.Add(transportControls);

		SizeChanged += OnSizeChanged;
	}

	/// <summary>
	/// Shows the swap chain whose composition surface handle is <paramref name="handle"/>; a no-op for the handle already shown.
	/// </summary>
	public void ShowSwapChain(ulong handle)
	{
		if (handle is 0 || handle == swapChainHandle)
		{
			return;
		}

		SwapChainPanelInterop.SetSwapChainHandle(videoPanel, (nint)handle);
		swapChainHandle = handle;
	}

	/// <summary>
	/// Sizes the video to the swap chain, which has the natural size of the video.
	/// </summary>
	public void SetVideoSize(int width, int height)
	{
		if (width <= 0 || height <= 0)
		{
			return;
		}

		videoPanel.Width = width;
		videoPanel.Height = height;
		videoBox.Visibility = Visibility.Visible;
	}

	public void SetAspect(Aspect aspect) => videoBox.Stretch = aspect switch
	{
		Aspect.AspectFill => Stretch.UniformToFill,
		Aspect.Fill => Stretch.Fill,
		_ => Stretch.Uniform,
	};

	/// <summary>
	/// Toggles the video between fitting and filling the view, as the zoom button of MediaPlayerElement's transport controls does.
	/// </summary>
	public void ToggleZoom() =>
		videoBox.Stretch = videoBox.Stretch is Stretch.UniformToFill ? Stretch.Uniform : Stretch.UniformToFill;

	// AspectFill makes the Viewbox larger than the view: the view clips it
	void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
		Clip = new RectangleGeometry { Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height) };
}
