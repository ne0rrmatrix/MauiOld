using System.Diagnostics;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>Reads the store in which PlayReady keeps the licenses that may be stored.</summary>
static class LicenseStore
{
	/// <summary>The environment variable that gives a scenario process another folder for its PlayReady data.</summary>
	public const string FolderVariable = "CTM_PLAYREADY_DATA_FOLDER";

	const string folderPrefix = "PlayReadyData-";

	public static string CreateFolderPath() => Path.Combine(AppContext.BaseDirectory, folderPrefix + Guid.NewGuid().ToString("N"));

	/// <summary>Waits until Windows has closed the store. Its protected process keeps it open for a moment after the process that played has
	/// ended.</summary>
	public static async Task WaitUntilClosedAsync(string dataFolder)
	{
		var stopwatch = Stopwatch.StartNew();
		while (true)
		{
			try
			{
				using var file = new FileStream(GetStorePath(dataFolder), FileMode.Open, FileAccess.Read, FileShare.None);
				Console.WriteLine($"  Windows closed the license store after {stopwatch.ElapsedMilliseconds} ms");
				return;
			}
			catch (IOException) when (stopwatch.Elapsed < TimeSpan.FromSeconds(30))
			{
				await Task.Delay(50);
			}
		}
	}

	/// <summary>Counts the licenses for software DRM. Windows has no API for that, but each one starts with the header of the PlayReady license format.</summary>
	public static int CountLicenses(string dataFolder)
	{
		using var file = new FileStream(GetStorePath(dataFolder), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using var content = new MemoryStream();
		file.CopyTo(content);
		return content.GetBuffer().AsSpan(0, (int)content.Length).Count("XMR\0"u8);
	}

	static string GetStorePath(string dataFolder) => Path.Combine(dataFolder, "PRStore", "mspr.hds");

	/// <summary>Deletes the folder, unless Windows still has a file in it open: then <see cref="DeleteOldFolders"/> does it later.</summary>
	public static bool TryDeleteFolder(string folder)
	{
		try
		{
			Directory.Delete(folder, recursive: true);
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	/// <summary>Deletes the folders of earlier runs. The scenarios run in several processes at the same time, so those of the last hour stay.</summary>
	public static void DeleteOldFolders()
	{
		foreach (var folder in Directory.EnumerateDirectories(AppContext.BaseDirectory, folderPrefix + "*").Where(f => Directory.GetCreationTimeUtc(f) < DateTime.UtcNow.AddHours(-1)).ToList())
		{
			TryDeleteFolder(folder);
		}
	}
}
