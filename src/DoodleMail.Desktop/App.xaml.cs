// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Text;
using System.Windows;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Starts the DoodleMail desktop client and registers legacy character encodings for reading mail.
	/// </summary>
	/// <remarks>
	/// The code-page provider is registered before the first message is opened so that
	/// decoders can resolve legacy character sets declared by MIME text parts.
	/// </remarks>
	public partial class App : Application
	{
		ParserErrorLog? parserErrors;
		ActionTiming? closeTiming;

		/// <summary>
		/// Starts the close timer on the first request and keeps it alive through application exit.
		/// </summary>
		internal ActionTiming BeginClose ()
		{
			return closeTiming ??= ActionTiming.Start ("MainWindow.CloseWindow");
		}

		/// <summary>
		/// Updates the font and spacing resources used by both message list layouts and the folder tree.
		/// </summary>
		internal void ApplyListDensity (ListDensity density)
		{
			const double point = 96d / 72d;
			var (offset, spacing) = density switch {
				ListDensity.Small => (-1, -1),
				ListDensity.Medium => (0, 0),
				ListDensity.Large => (2, 2),
				_ => throw new ArgumentOutOfRangeException (nameof (density))
			};
			var size = SystemFonts.MessageFontSize + offset * point;

			Resources["ListTextSize"] = size;
			Resources["ListSecondarySize"] = size - point;
			Resources["CardPadding"] = new Thickness (6, 7 + spacing, 6, 7 + spacing);
			Resources["TableRowPadding"] = new Thickness (2, 1 + spacing, 2, 1 + spacing);
			Resources["FolderRowPadding"] = new Thickness (0, 2 + spacing, 1, 2 + spacing);
		}

		/// <summary>
		/// Registers mail text encodings and starts parser diagnostics before raising the WPF startup event.
		/// </summary>
		/// <remarks>
		/// Startup handlers can open messages immediately: the code-page provider and parser log are already available.
		/// </remarks>
		/// <param name="e">Startup event data supplied by WPF.</param>
		protected override void OnStartup (StartupEventArgs e)
		{
			Encoding.RegisterProvider (CodePagesEncodingProvider.Instance);
			ApplyListDensity (Preferences.User.Density);
			SetGravatar (Preferences.User.Get<bool> ("gravatarPhotos"));
			parserErrors = new ParserErrorLog (Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "Logs"));
			base.OnStartup (e);
		}

		/// <summary>
		/// Raises the WPF exit event before shutting down parser diagnostics and action timing.
		/// </summary>
		/// <remarks>
		/// Diagnostics remain available while exit handlers run.
		/// </remarks>
		/// <param name="e">Exit event data supplied by WPF.</param>
		protected override void OnExit (ExitEventArgs e)
		{
			base.OnExit (e);
			parserErrors?.Dispose ();
			closeTiming?.Dispose ();
			ActionTiming.Shutdown ();
		}
	}
}
