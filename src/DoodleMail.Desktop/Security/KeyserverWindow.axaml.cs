// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Presents public key matches without changing the local key store.
	/// </summary>
	/// <remarks>
	/// The dialog returns <see langword="true"/> when the selected certificate is ready for the caller to import.
	/// Closing the window cancels any pending lookup or download.
	/// </remarks>
	internal partial class KeyserverWindow : Window
	{
		List<KeyserverMatch> matches = [];
		CancellationTokenSource? active;

		/// <summary>
		/// Opens an empty lookup form without contacting the keyserver.
		/// </summary>
		/// <remarks>
		/// The initial provider is keys.openpgp.org. The query is sent only when the user starts a search.
		/// </remarks>
		internal KeyserverWindow ()
		{
			InitializeComponent ();
			Provider.SelectedItem = Directory;
			Opened += (_, _) => Query.Focus ();
		}

		/// <summary>
		/// Gets the public certificate selected for import.
		/// </summary>
		/// <value>The binary public key ring, or <see langword="null"/> until the selection succeeds.</value>
		internal byte[]? Certificate { get; private set; }

		void OnQueryChanged (object? sender, TextChangedEventArgs e) => ResetResults ();

		void OnSourceChanged (object? sender, SelectionChangedEventArgs e)
		{
			QueryLabel.Content = Provider.SelectedItem == Domain ? "Exact _email address" :
				Provider.SelectedItem == Ubuntu ? "_Name, email address, or fingerprint" : "Exact _email address or full fingerprint";
			ResetResults ();
		}

		void ResetResults ()
		{
			matches = [];
			ShowUnnamed.IsVisible = false;
			Results.ItemsSource = null;
			Status.Text = "";
			Search.IsEnabled = !string.IsNullOrWhiteSpace (Query.Text);
		}

		void OnSelection (object? sender, SelectionChangedEventArgs e) => Import.IsEnabled = active == null && Results.SelectedItem != null;

		async void OnSearch (object? sender, RoutedEventArgs e) => await LookupAsync (null);

		void OnFilter (object? sender, RoutedEventArgs e) => DisplayMatches ();

		void OnCancel (object? sender, RoutedEventArgs e) => Close (false);

		void DisplayMatches ()
		{
			int unnamed = matches.Count (match => match.Identities.Length == 0);
			bool filter = unnamed > 0 && matches.Count > 1;

			ShowUnnamed.IsVisible = filter;
			ShowUnnamed.Content = $"Show keys without a listed identity ({unnamed})";

			var visible = filter && ShowUnnamed.IsChecked != true ? matches.Where (match => match.Identities.Length != 0).ToList () : matches;

			Results.ItemsSource = visible;

			if (Provider.SelectedItem == Domain)
				Status.Text = matches.Count == 0 ? "The domain returned no key for this address. Try keys.openpgp.org." : $"Published by the email domain: {matches.Count}. Compare the fingerprint before importing.";
			else if (Provider.SelectedItem == Directory)
				Status.Text = matches.Count != 0 ? "Found on keys.openpgp.org. Compare the fingerprint before importing." :
					KeyserverLookup.IsDomainQuery ((Query.Text ?? "").Trim ()) ? "No match on keys.openpgp.org. Try Email domain (WKD) or the Ubuntu keyserver." : "No match on keys.openpgp.org. Try the Ubuntu keyserver.";
			else if (matches.Count == 0)
				Status.Text = "No match on the Ubuntu keyserver. Try keys.openpgp.org with an exact email address or fingerprint.";
			else if (visible.Count < matches.Count)
				Status.Text = $"Keyserver returned {matches.Count} keys; {visible.Count} have a listed identity. " +
					(KeyserverLookup.IsDomainQuery ((Query.Text ?? "").Trim ()) ? "Try Email domain (WKD), or search for a known full fingerprint." : "Try searching for a known full fingerprint.");
			else
				Status.Text = $"Keyserver returned {matches.Count} key(s). Select a key to import.";
		}

		async void OnImport (object? sender, RoutedEventArgs e)
		{
			if (Results.SelectedItem is KeyserverMatch selected)
				await LookupAsync (selected);
		}

		async Task LookupAsync (KeyserverMatch? selected)
		{
			if (active != null)
				return;

			using var request = new CancellationTokenSource ();

			active = request;
			Query.IsEnabled = Search.IsEnabled = Provider.IsEnabled = ShowUnnamed.IsEnabled = Results.IsEnabled = Import.IsEnabled = false;

			try {
				if (selected == null) {
					Results.ItemsSource = null;
					ShowUnnamed.IsVisible = false;
					ShowUnnamed.IsChecked = false;
					Status.Text = $"Searching {(Provider.SelectedItem as ComboBoxItem)?.Content}...";

					var query = (Query.Text ?? "").Trim ();

					matches = Provider.SelectedItem == Domain ? await KeyserverLookup.SearchDomainAsync (query, request.Token) :
						Provider.SelectedItem == Ubuntu ? await KeyserverLookup.SearchAsync (query, request.Token) : await KeyserverLookup.SearchDirectoryAsync (query, request.Token);

					request.Token.ThrowIfCancellationRequested ();

					DisplayMatches ();
				} else {
					Status.Text = "Downloading the selected public key...";

					var bytes = selected.Certificate ?? await KeyserverLookup.DownloadAsync (selected, request.Token);

					request.Token.ThrowIfCancellationRequested ();

					Certificate = bytes;
					Close (true);
				}
			} catch (OperationCanceledException) {
				if (!request.IsCancellationRequested)
					Status.Text = "The lookup timed out. Try again.";
			} catch (Exception ex) when (ex is HttpRequestException || OpenPgpProfile.IsKeyError (ex)) {
				Status.Text = "Public key lookup failed: " + ex.Message;
			} finally {
				active = null;
				Query.IsEnabled = Search.IsEnabled = Provider.IsEnabled = ShowUnnamed.IsEnabled = Results.IsEnabled = true;
				Import.IsEnabled = Results.SelectedItem != null;
			}
		}

		/// <summary>
		/// Cancels outstanding network work when the user leaves the dialog.
		/// </summary>
		/// <param name="e">The close notification passed to the base window after requesting cancellation.</param>
		protected override void OnClosed (EventArgs e)
		{
			active?.Cancel ();
			base.OnClosed (e);
		}
	}
}
