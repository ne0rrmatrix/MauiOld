using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Maui.Extensions;
using CommunityToolkit.Maui.Primitives;
using CommunityToolkit.Maui.Views;
using Microsoft.Maui.Devices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using WinRT.Interop;
using Application = Microsoft.Maui.Controls.Application;
using Grid = Microsoft.UI.Xaml.Controls.Grid;
using Page = Microsoft.Maui.Controls.Page;

namespace CommunityToolkit.Maui.Core.Views;

/// <summary>
/// The user-interface element that represents the <see cref="MediaElement"/> on Windows.
/// </summary>
public partial class MauiMediaElement : Grid, IDisposable
{
	readonly Popup popup = new();
	readonly Grid fullScreenGrid = new();
	readonly MediaPlayerElement mediaPlayerElement;
	readonly CustomTransportControls? customTransportControls;

	// The native PlayReady surface: drmHost holds the video (a SwapChainPanel showing the media engine's swap chain, in a
	// Viewbox that applies the Aspect) and the transport overlay over it. It replaces mediaPlayerElement while DRM plays.
	Grid? drmHost;
	Viewbox? drmVideoBox;
	SwapChainPanel? drmVideoPanel;
	DrmTransportOverlay? drmOverlay;
	ulong boundSurfaceHandle;
	Aspect currentAspect = Aspect.AspectFit;

	bool doesNavigationBarExistBeforeFullScreen;
	bool isDisposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="MauiMediaElement"/> class.
	/// </summary>
	/// <param name="mediaPlayerElement"></param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="mediaPlayerElement"/> is <see langword="null"/>.</exception>
	public MauiMediaElement(MediaPlayerElement mediaPlayerElement)
	{
		ArgumentNullException.ThrowIfNull(mediaPlayerElement);

		LoadResourceDictionary();
		this.mediaPlayerElement = mediaPlayerElement;
		customTransportControls = SetTransportControls();
		Children.Add(this.mediaPlayerElement);
	}

	/// <summary>
	/// Finalizer
	/// </summary>
	~MauiMediaElement() => Dispose(false);

	/// <summary>
	/// Gets the presented page.
	/// </summary>
	protected static Page CurrentPage =>
		PageExtensions.GetCurrentPage(Application.Current?.Windows.FirstOrDefault()?.Page ?? throw new InvalidOperationException($"{nameof(Page)} cannot be null."));

	/// <summary>
	/// Swaps the child view to the native PlayReady DRM surface. WinUI 3's <see cref="MediaPlayerElement"/> cannot
	/// render protected content, so the native media engine renders it into a windowless swap chain, whose handle
	/// <see cref="BindNativeSurface"/> gives to a <see cref="SwapChainPanel"/>. The panel is part of the XAML tree:
	/// XAML draws over it, clips it and moves it with the page.
	/// </summary>
	public void SwapToNativePlayReady(DrmTransportOverlay transportOverlay)
	{
		CleanupNativePlayReady();

		drmOverlay = transportOverlay;
		drmOverlay.HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch;
		drmOverlay.VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch;

		// Apply the custom transport controls style from the resource dictionary
		if (Resources.TryGetValue("customTransportcontrols", out object styleObj) &&
			styleObj is Microsoft.UI.Xaml.Style customStyle)
		{
			transportOverlay.Style = customStyle;
		}

		// The panel shows the swap chain at one swap chain pixel per DIP, so it is sized to the video's natural size
		// (UpdateNativeVideoNaturalSize) and the Viewbox scales it to the host like MediaPlayerElement's Stretch
		drmVideoPanel = new SwapChainPanel();
		drmVideoBox = new Viewbox
		{
			Child = drmVideoPanel,
			Stretch = GetStretch(currentAspect),
			HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
			VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
			Visibility = Microsoft.UI.Xaml.Visibility.Collapsed,
		};

		drmHost = new Grid
		{
			Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black),
		};
		drmHost.Children.Add(drmVideoBox);
		drmHost.Children.Add(drmOverlay);
		drmHost.SizeChanged += OnDrmHostSizeChanged;

		var isInFullScreen = fullScreenGrid.Children.Remove(mediaPlayerElement);
		Children.Remove(mediaPlayerElement);
		(isInFullScreen ? fullScreenGrid.Children : Children).Add(drmHost);
	}

	/// <summary>
	/// Shows the native backend's swap chain, given as the handle of its composition surface. A no-op when the
	/// handle hasn't changed since the last bind, or when no DRM surface is shown.
	/// </summary>
	internal void BindNativeSurface(ulong handle)
	{
		if (handle is 0 || handle == boundSurfaceHandle || drmVideoPanel is null)
		{
			return;
		}

		SwapChainPanelInterop.SetSwapChainHandle(drmVideoPanel, (nint)handle);
		boundSurfaceHandle = handle;
	}

	/// <summary>
	/// Removes the DRM surface and its transport overlay, and restores the standard <see cref="MediaPlayerElement"/>
	/// to the visual tree, in full screen if the DRM surface was.
	/// </summary>
	internal void CleanupNativePlayReady()
	{
		if (drmHost is null)
		{
			return;
		}

		drmHost.SizeChanged -= OnDrmHostSizeChanged;
		var wasInFullScreen = fullScreenGrid.Children.Remove(drmHost);
		Children.Remove(drmHost);
		drmHost.Children.Clear();

		drmHost = null;
		drmVideoBox = null;
		drmVideoPanel = null;
		drmOverlay = null;
		boundSurfaceHandle = 0;

		if (!Children.Contains(mediaPlayerElement) && !fullScreenGrid.Children.Contains(mediaPlayerElement))
		{
			(wasInFullScreen ? fullScreenGrid.Children : Children).Add(mediaPlayerElement);
		}
	}

	/// <summary>Updates how the native video is scaled or cropped within the DRM surface.</summary>
	internal void UpdateNativeAspect(Aspect aspect)
	{
		currentAspect = aspect;
		drmVideoBox?.Stretch = GetStretch(aspect);
	}

	/// <summary>
	/// Toggles the native video between fitting and filling the DRM surface, as the zoom button of
	/// <see cref="MediaPlayerElement"/>'s transport controls does. Like that button, it leaves <see cref="Aspect"/> unchanged.
	/// </summary>
	internal void ToggleNativeZoom()
	{
		if (drmVideoBox is null)
		{
			return;
		}

		drmVideoBox.Stretch = drmVideoBox.Stretch is Microsoft.UI.Xaml.Media.Stretch.UniformToFill
			? Microsoft.UI.Xaml.Media.Stretch.Uniform
			: Microsoft.UI.Xaml.Media.Stretch.UniformToFill;
	}

	/// <summary>Sizes the video panel to the native backend's swap chain, the video's natural size.</summary>
	internal void UpdateNativeVideoNaturalSize(int width, int height)
	{
		if (width <= 0 || height <= 0 || drmVideoPanel is null || drmVideoBox is null)
		{
			return;
		}

		drmVideoPanel.Width = width;
		drmVideoPanel.Height = height;
		drmVideoBox.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
	}

	static Microsoft.UI.Xaml.Media.Stretch GetStretch(Aspect aspect) => aspect switch
	{
		Aspect.AspectFill => Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
		Aspect.Fill => Microsoft.UI.Xaml.Media.Stretch.Fill,
		_ => Microsoft.UI.Xaml.Media.Stretch.Uniform,
	};

	// AspectFill makes the Viewbox larger than the host: clip it to the host
	static void OnDrmHostSizeChanged(object sender, SizeChangedEventArgs e) =>
		((UIElement)sender).Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height) };

	/// <summary>
	/// Toggles fullscreen mode. Called by the DRM transport overlay's fullscreen button.
	/// </summary>
	internal void ToggleFullScreen() => OnFullScreenButtonClick(this, new RoutedEventArgs());

	/// <summary>
	/// Releases the managed and unmanaged resources used by the <see cref="MauiMediaElement"/>.
	/// </summary>
	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	[LibraryImport("user32.dll")]
	internal static partial IntPtr GetForegroundWindow();

	/// <summary>
	/// Safely gets the foreground window handle, returning null if no foreground window exists.
	/// </summary>
	internal static IntPtr? TryGetForegroundWindow()
	{
		var hwnd = GetForegroundWindow();
		return hwnd == IntPtr.Zero ? null : hwnd;
	}

	/// <summary>
	/// Releases the managed and unmanaged resources used by the <see cref="MauiMediaElement"/>.
	/// </summary>
	protected virtual void Dispose(bool disposing)
	{
		if (isDisposed)
		{
			return;
		}

		if (disposing)
		{
			CleanupNativePlayReady();

			// The button is a XAML object: only Dispose(true) may touch it, Dispose(false) runs on the finalizer thread
			if (customTransportControls?.FullScreenButton is not null)
			{
				customTransportControls.FullScreenButton.Click -= OnFullScreenButtonClick;
			}

			var mediaPlayer = mediaPlayerElement.MediaPlayer;
			mediaPlayer.Pause();

			// Assigning Source starts an engine load whose async error work item races MediaPlayer.Dispose, an access violation in MFMediaEngine
			var attachedSource = mediaPlayer.Source;
			if (attachedSource is not null)
			{
				mediaPlayer.Source = null;
			}

			mediaPlayerElement.SetMediaPlayer(null);

			// https://learn.microsoft.com/en-us/windows/uwp/audio-video-camera/play-audio-and-video-with-mediaplayer Shows how to dispose the MediaSource
			(attachedSource as Windows.Media.Core.MediaSource)?.Dispose();
			mediaPlayer.Dispose();
		}

		isDisposed = true;
	}

	static AppWindow GetAppWindowForCurrentWindow()
	{
		var windowHandle = TryGetForegroundWindow() ?? throw new InvalidOperationException("No foreground window found.");
		var id = Win32Interop.GetWindowIdFromWindow(windowHandle);
		return AppWindow.GetFromWindowId(id);
	}

	// The foreground window can be another one than this element's: another window of the app (or of another app) is in front when the
	// button is pressed from the keyboard or by assistive technology.
	AppWindow? GetAppWindowOfThisElement() =>
		XamlRoot?.ContentIslandEnvironment is Microsoft.UI.Content.ContentIslandEnvironment environment && environment.AppWindowId.Value is not 0
			? AppWindow.GetFromWindowId(environment.AppWindowId)
			: null;

	static Page GetCurrentPageOfWindow(AppWindow appWindow) =>
		Application.Current?.Windows.FirstOrDefault(window => window.Handler?.PlatformView is Microsoft.UI.Xaml.Window platformWindow && platformWindow.AppWindow.Id == appWindow.Id)?.Page is Page page
			? PageExtensions.GetCurrentPage(page)
			: CurrentPage;

	void LoadResourceDictionary()
	{
		var assembly = Assembly.GetExecutingAssembly();
		using Stream? stream = assembly.GetManifestResourceStream("ResourceDictionary.windows.xaml");
		if (stream is null)
		{
			return;
		}
		using StreamReader reader = new(stream);
		var xaml = reader.ReadToEnd();
		var resourceDictionary = (Microsoft.UI.Xaml.ResourceDictionary)XamlReader.Load(xaml);
		if (resourceDictionary is null)
		{
			return;
		}
		Resources.MergedDictionaries.Add(resourceDictionary);
	}
	void ApplyCustomStyle()
	{
		if (Resources.TryGetValue("customTransportcontrols", out object styleObj) &&
			styleObj is Microsoft.UI.Xaml.Style customStyle && mediaPlayerElement is not null && mediaPlayerElement.TransportControls is not null)
		{
			mediaPlayerElement.TransportControls.Style = customStyle;
		}
	}

	CustomTransportControls SetTransportControls()
	{
		mediaPlayerElement.TransportControls.IsEnabled = false;
		var temp = new CustomTransportControls()
		{
			IsZoomButtonVisible = true,
			IsZoomEnabled = true,
			IsVolumeButtonVisible = true,
			IsVolumeEnabled = true,
			IsSeekBarVisible = true,
			IsSeekEnabled = true,
			IsEnabled = true,
			IsRepeatButtonVisible = true,
			IsRepeatEnabled = true,
			IsNextTrackButtonVisible = true,
			IsPreviousTrackButtonVisible = true,
			IsFastForwardButtonVisible = true,
			IsFastForwardEnabled = true,
			IsFastRewindButtonVisible = true,
			IsFastRewindEnabled = true,
			IsPlaybackRateButtonVisible = true,
			IsPlaybackRateEnabled = true,
			IsCompact = false,
		};
		temp.OnTemplateLoaded += (s, e) =>
		{
			if (temp.FullScreenButton is null)
			{
				return;
			}
			temp.FullScreenButton.Click += OnFullScreenButtonClick;
		};
		mediaPlayerElement.TransportControls = temp;
		ApplyCustomStyle();
		return temp;
	}

	/// <summary>
	/// Toggles full screen for the surface that is shown: the native DRM surface (<see cref="drmHost"/>) while
	/// PlayReady plays, otherwise the standard <see cref="mediaPlayerElement"/>.
	/// </summary>
	void OnFullScreenButtonClick(object sender, RoutedEventArgs e)
	{
		var appWindow = GetAppWindowOfThisElement() ?? GetAppWindowForCurrentWindow();
		var currentPage = GetCurrentPageOfWindow(appWindow);
		FrameworkElement activeSurface = (FrameworkElement?)drmHost ?? mediaPlayerElement;

		// The window can also enter or leave full screen without this button (F11, the app, the user), so the element and the navigation bar
		// are only changed when they are not already as the new presenter needs them.
		var isElementInFullScreenPopup = fullScreenGrid.Children.Contains(activeSurface);

		if (appWindow.Presenter.Kind is AppWindowPresenterKind.FullScreen)
		{
			appWindow.SetPresenter(AppWindowPresenterKind.Default);

			if (!isElementInFullScreenPopup)
			{
				return;
			}

			Shell.SetNavBarIsVisible(currentPage, doesNavigationBarExistBeforeFullScreen);

			popup.IsOpen = false;
			popup.Child = null;
			fullScreenGrid.Children.Clear();
			fullScreenGrid.ClearValue(WidthProperty);
			fullScreenGrid.ClearValue(HeightProperty);
			Children.Add(activeSurface);

			// Back to the size the layout gives it: MAUI arranges the platform view without setting its Width and Height
			activeSurface.ClearValue(WidthProperty);
			activeSurface.ClearValue(HeightProperty);
		}
		else
		{
			appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);

			// The window left full screen without this button while the element was shown full screen: the element is still in the popup,
			// and the navigation bar is still hidden, so its saved state must stay
			if (isElementInFullScreenPopup)
			{
				return;
			}

			doesNavigationBarExistBeforeFullScreen = Shell.GetNavBarIsVisible(currentPage);
			Shell.SetNavBarIsVisible(currentPage, false);

			var displayInfo = DeviceDisplay.Current.MainDisplayInfo;
			var fullScreenWidth = displayInfo.Width / displayInfo.Density;
			var fullScreenHeight = displayInfo.Height / displayInfo.Density;
			activeSurface.Width = fullScreenWidth;
			activeSurface.Height = fullScreenHeight;

			// A Popup measures its child without a limit, so the grid gets the display's size too
			fullScreenGrid.Width = fullScreenWidth;
			fullScreenGrid.Height = fullScreenHeight;

			Children.Clear();
			fullScreenGrid.Children.Add(activeSurface);

			// The grid has the display's size, so pinning it at the top left of the root covers the screen
			popup.XamlRoot = activeSurface.XamlRoot;
			popup.HorizontalOffset = 0;
			popup.VerticalOffset = 0;
			popup.ShouldConstrainToRootBounds = false;
			popup.VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Top;
			popup.HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Left;
			popup.Child = fullScreenGrid;

			if (!popup.IsOpen)
			{
				popup.IsOpen = true;
			}
		}
	}
}
