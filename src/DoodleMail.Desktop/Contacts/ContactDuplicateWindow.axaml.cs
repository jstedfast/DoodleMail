// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The result of reviewing one incoming contact. Closing the window cancels the rest of the batch.
	/// </summary>
	/// <remarks>
	/// Skipping advances to the next contact. A decision to add a separate contact supplies fields
	/// without a target, whereas both merge and replace retain the reviewed destination version.
	/// </remarks>
	/// <param name="Skip">Whether to continue the batch without writing this contact.</param>
	/// <param name="Target">The reviewed contact to update, or <see langword="null"/> for an addition or skip.</param>
	/// <param name="Fields">The resolved values to save, or <see langword="null"/> when skipping.</param>
	internal sealed record ContactCopyDecision (bool Skip, ReviewedContact? Target, ContactChange? Fields);

	/// <summary>
	/// Compares an incoming contact with an explicitly chosen destination without making any writes.
	/// </summary>
	/// <remarks>
	/// The caller applies the returned <see cref="ContactCopyDecision"/>. A dismissed dialog
	/// returns no decision, indicating that the caller should stop the batch.
	/// </remarks>
	internal partial class ContactDuplicateWindow : Window
	{
		readonly Func<string, CancellationToken, Task<ReviewedContact>> read;
		readonly List<Bitmap> pictures = [];
		readonly ContactChange incoming;
		readonly ContactChange[] matches;
		readonly MailHost? provider;
		CancellationTokenSource? loading;
		ReviewedContact? reviewed;
		ContactMerge? comparison;

		/// <summary>
		/// Prompts for a candidate when several match. Reads the current version before enabling Merge or Replace.
		/// </summary>
		/// <remarks>
		/// A single candidate is selected automatically. Selecting another candidate cancels the
		/// previous read. A refreshed contact that no longer matches cannot be overwritten.
		/// </remarks>
		/// <param name="name">The source contact name to display in the heading.</param>
		/// <param name="destination">The destination address book label.</param>
		/// <param name="incoming">The values proposed for the copy.</param>
		/// <param name="matches">Possible duplicates from the destination index.</param>
		/// <param name="provider">The destination provider, or <see langword="null"/> for the local book.</param>
		/// <param name="read">Reads the current destination contact by ID using the selection's cancellation token.</param>
		internal ContactDuplicateWindow (string name, string destination, ContactChange incoming, ContactChange[] matches, MailHost? provider,
			Func<string, CancellationToken, Task<ReviewedContact>> read)
		{
			InitializeComponent ();
			this.incoming = incoming;
			this.matches = matches;
			this.provider = provider;
			this.read = read;

			Heading.Text = $"Copy {name} to {destination}";

			var labels = matches.Select (match => string.Join ("  |  ", new[] { match.DisplayName, match.Company,
				string.Join (", ", match.Addresses.Select (a => a.Address)), ContactDuplicateIndex.MatchReason (incoming, match) }
				.Where (s => !string.IsNullOrEmpty (s)))).ToArray ();
			var ambiguous = labels.GroupBy (s => s).Where (g => g.Count () > 1).Select (g => g.Key).ToHashSet ();

			Matches.ItemsSource = labels.Select ((s, i) => ambiguous.Contains (s) ? $"{s} ({matches[i].Id})" : s).ToArray ();
			Notice.Text = "Choose a destination contact to compare, add a separate contact, or skip this one.";
			Matches.SelectionChanged += OnMatchChanged;

			if (matches.Length == 1)
				Matches.SelectedIndex = 0;

			Closed += (_, _) => {
				loading?.Cancel ();
				ClearComparison ();
			};
		}

		void ClearComparison ()
		{
			Merge.IsEnabled = Replace.IsEnabled = false;
			comparison = null;
			reviewed = null;
			Rows.Children.Clear ();

			foreach (var picture in pictures)
				picture.Dispose ();

			pictures.Clear ();
		}

		async void OnMatchChanged (object? sender, SelectionChangedEventArgs e)
		{
			loading?.Cancel ();
			ClearComparison ();

			if (Matches.SelectedIndex < 0)
				return;

			using var stop = new CancellationTokenSource ();

			loading = stop;
			Notice.Text = "Reading the destination contact...";

			try {
				var latest = await read (matches[Matches.SelectedIndex].Id, stop.Token);

				if (stop.IsCancellationRequested)
					return;

				var reason = ContactDuplicateIndex.MatchReason (incoming, latest.Fields);

				if (reason == null) {
					Notice.Text = "This contact changed and no longer matches. It will not be overwritten.";
					return;
				}

				comparison = new ContactMerge (latest.Fields, incoming, provider);

				foreach (var field in comparison.Differences)
					AddField (field, latest.Fields);

				reviewed = latest;
				Notice.Text = comparison.Differences.Count == 0 ? reason + ". No editable field differs." : reason + ". Review the differences below.";
				Merge.IsEnabled = Replace.IsEnabled = true;
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
				// Closing or selecting another candidate cancels only this preview.
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (!stop.IsCancellationRequested) {
					ClearComparison ();
					Notice.Text = "Cannot review this destination contact: " + ex.Message;
				}
			} finally {
				if (loading == stop)
					loading = null;
			}
		}

		Control ValueControl (string value, byte[]? photo)
		{
			if (photo == null)
				return new TextBlock { Text = value.Length == 0 ? "(empty)" : value, TextWrapping = TextWrapping.Wrap };

			var bitmap = App.DecodeContactThumbnail (photo, 80);

			pictures.Add (bitmap);
			return new Image { Source = bitmap, Width = 80, Height = 80, HorizontalAlignment = HorizontalAlignment.Left };
		}

		void AddField (ContactDifference field, ContactChange before)
		{
			var row = new Grid { ColumnDefinitions = new ColumnDefinitions ("120,*,*,136"), ColumnSpacing = 10 };
			var left = ValueControl (field.Existing, field.Label == "Picture" ? before.Photo : null);
			var right = ValueControl (field.Incoming, field.Label == "Picture" ? incoming.Photo : null);
			var choice = new ComboBox { ItemsSource = field.CanCombine ? new[] { "Destination", "Incoming", "Combine" } : ["Destination", "Incoming"],
				SelectedIndex = (int) field.Choice, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top };

			AutomationProperties.SetName (choice, "Merge choice for " + field.Label);
			choice.SelectionChanged += (_, _) => field.Choice = (MergeValue) choice.SelectedIndex;
			Grid.SetColumn (left, 1);
			Grid.SetColumn (right, 2);
			Grid.SetColumn (choice, 3);
			row.Children.Add (new TextBlock { Text = field.Label, TextWrapping = TextWrapping.Wrap });
			row.Children.Add (left);
			row.Children.Add (right);
			row.Children.Add (choice);
			Rows.Children.Add (row);
		}

		void Finish (bool replace)
		{
			if (reviewed == null || comparison == null)
				return;

			var fields = comparison.Resolve (replace);

			if (reviewed.Remote != null) {
				try {
					ProviderContactsApi.PrepareCopyEdit (reviewed.Remote, fields);
				} catch (Exception ex) when (ex is ArgumentException or System.IO.InvalidDataException) {
					Notice.Text = ex.Message + " Adjust the merge choices or skip this contact.";
					return;
				}
			}

			Close (new ContactCopyDecision (false, reviewed, fields));
		}

		void OnReplace (object? sender, RoutedEventArgs e) => Finish (true);
		void OnMerge (object? sender, RoutedEventArgs e) => Finish (false);
		void OnAdd (object? sender, RoutedEventArgs e) => Close (new ContactCopyDecision (false, null, incoming));
		void OnSkip (object? sender, RoutedEventArgs e) => Close (new ContactCopyDecision (true, null, null));
		void OnCancel (object? sender, RoutedEventArgs e) => Close ();
	}
}
