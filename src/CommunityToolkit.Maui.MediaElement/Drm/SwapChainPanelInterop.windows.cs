using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace CommunityToolkit.Maui.Core.Views;

/// <summary>
/// Shows a composition swap chain, given as a handle, in a <see cref="SwapChainPanel"/>: the native PlayReady player's
/// media engine renders the protected video into a windowless swap chain and publishes its shareable handle
/// (IMFMediaEngineEx::GetVideoSwapchainHandle). <c>ISwapChainPanelNative2::SetSwapChainHandle</c> puts that swap chain
/// in the XAML tree, so XAML draws over it, clips it and moves it with the page, unlike a child window.
/// </summary>
static unsafe partial class SwapChainPanelInterop
{
	// microsoft.ui.xaml.media.dxinterop.h (Windows App SDK)
	static readonly Guid iidSwapChainPanelNative2 = new("88fd8248-10da-4810-bb4c-010dd27faea9");

	/// <summary>
	/// Sets the swap chain that <paramref name="panel"/> shows. Call it on the UI thread.
	/// </summary>
	public static void SetSwapChainHandle(SwapChainPanel panel, nint swapChainHandle)
	{
		var panelInspectable = ((IWinRTObject)panel).NativeObject.ThisPtr;
		Marshal.ThrowExceptionForHR(Marshal.QueryInterface(panelInspectable, in iidSwapChainPanelNative2, out var panelNative));
		try
		{
			var swapChainPanelNative = ComInterfaceMarshaller<ISwapChainPanelNative2>.ConvertToManaged((void*)panelNative)
				?? throw new InvalidOperationException("The SwapChainPanel does not implement ISwapChainPanelNative2");
			Marshal.ThrowExceptionForHR(swapChainPanelNative.SetSwapChainHandle(swapChainHandle));
		}
		finally
		{
			Marshal.Release(panelNative);
		}
	}
}

[GeneratedComInterface]
[Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
partial interface ISwapChainPanelNative
{
	[PreserveSig]
	int SetSwapChain(nint swapChain);
}

[GeneratedComInterface]
[Guid("88fd8248-10da-4810-bb4c-010dd27faea9")]
partial interface ISwapChainPanelNative2 : ISwapChainPanelNative
{
	[PreserveSig]
	int SetSwapChainHandle(nint swapChainHandle);
}
