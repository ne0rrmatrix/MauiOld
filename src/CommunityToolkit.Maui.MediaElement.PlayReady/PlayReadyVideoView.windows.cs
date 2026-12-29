using Microsoft.Maui;
using Microsoft.UI;
using Microsoft.UI.Content;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.ClosedCaptioning;
using Border = Microsoft.UI.Xaml.Controls.Border;
using Grid = Microsoft.UI.Xaml.Controls.Grid;
using HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment;
using SolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;
using TextAlignment = Microsoft.UI.Xaml.TextAlignment;
using VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The view of a <see cref="PlayReadyMediaPlayer"/>: the video, a <see cref="SwapChainPanel"/> that shows the native media
/// engine's swap chain, with the captions and the transport controls over it. The panel is part of the XAML tree, so XAML draws over it,
/// clips it and moves it with the page.
/// </summary>
sealed partial class PlayReadyVideoView : Grid
{
	readonly Viewbox videoBox;
	readonly SwapChainPanel videoPanel;
	readonly Border captionBox;
	readonly TextBlock captionText;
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

		captionText = new TextBlock
		{
			TextAlignment = TextAlignment.Center,
			TextWrapping = TextWrapping.Wrap,
		};
		captionBox = new Border
		{
			Child = captionText,
			Padding = new(8, 2, 8, 4),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Bottom,
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed,
		};

		Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
		Children.Add(videoBox);
		Children.Add(captionBox);
		Children.Add(transportControls);

		SizeChanged += OnSizeChanged;
	}

	/// <summary>
	/// Returns whether the view is in a window, and the handle of that window.
	/// </summary>
	public bool TryGetWindowHandle(out nint windowHandle)
	{
		windowHandle = XamlRoot?.ContentIslandEnvironment is ContentIslandEnvironment environment && environment.AppWindowId.Value is not 0
			? Win32Interop.GetWindowFromWindowId(environment.AppWindowId)
			: 0;
		return windowHandle is not 0;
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
	/// Shows the next swap chain also when its handle has the same value: Windows uses the values of closed handles again.
	/// </summary>
	public void ForgetSwapChain() => swapChainHandle = 0;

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

	/// <summary>
	/// Shows <paramref name="text"/> over the video in the user's caption style (Windows Settings, Accessibility, Captions), or no caption when it is empty.
	/// </summary>
	public void ShowCaption(string text)
	{
		if (text == captionText.Text)
		{
			return;
		}

		captionText.Text = text;
		captionBox.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		if (text.Length > 0)
		{
			ApplyCaptionStyle();
		}
	}

	void ApplyCaptionStyle()
	{
		var textColor = ClosedCaptionProperties.FontColor is ClosedCaptionColor.Default ? Microsoft.UI.Colors.White : ClosedCaptionProperties.ComputedFontColor;
		captionText.Foreground = new SolidColorBrush(textColor) { Opacity = GetOpacity(ClosedCaptionProperties.FontOpacity, 1) };

		var backgroundColor = ClosedCaptionProperties.BackgroundColor is ClosedCaptionColor.Default ? Microsoft.UI.Colors.Black : ClosedCaptionProperties.ComputedBackgroundColor;
		captionBox.Background = new SolidColorBrush(backgroundColor) { Opacity = GetOpacity(ClosedCaptionProperties.BackgroundOpacity, 0.75) };

		var fontScale = ClosedCaptionProperties.FontSize switch
		{
			ClosedCaptionSize.FiftyPercent => 0.5,
			ClosedCaptionSize.OneHundredFiftyPercent => 1.5,
			ClosedCaptionSize.TwoHundredPercent => 2,
			_ => 1,
		};
		captionText.FontSize = Math.Max(ActualHeight * 0.05, 14) * fontScale;
		captionBox.Margin = new(ActualWidth * 0.05, 0, ActualWidth * 0.05, ActualHeight * 0.05);
	}

	static double GetOpacity(ClosedCaptionOpacity opacity, double defaultOpacity) => opacity switch
	{
		ClosedCaptionOpacity.OneHundredPercent => 1,
		ClosedCaptionOpacity.SeventyFivePercent => 0.75,
		ClosedCaptionOpacity.TwentyFivePercent => 0.25,
		ClosedCaptionOpacity.ZeroPercent => 0,
		_ => defaultOpacity,
	};

	void OnSizeChanged(object sender, SizeChangedEventArgs e)
	{
		// AspectFill makes the Viewbox larger than the view: the view clips it
		Clip = new RectangleGeometry { Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height) };
		ApplyCaptionStyle();
	}
}
