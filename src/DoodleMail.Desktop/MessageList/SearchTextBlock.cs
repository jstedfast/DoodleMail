// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using DoodleMail.Storage;
using MailKit.Search;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays one message-list field with literal matches from the applied search.
	/// </summary>
	public sealed class SearchTextBlock : TextBlock
	{
		/// <summary>
		/// Supplies the active folder's highlights to realized rows. Combined results override them per row.
		/// </summary>
		internal static readonly AttachedProperty<MailSearchHighlights?> HighlightsProperty =
			AvaloniaProperty.RegisterAttached<SearchTextBlock, Control, MailSearchHighlights?> ("Highlights", inherits: true);

		/// <summary>
		/// Supplies a cached body excerpt only while the container displays this search result.
		/// </summary>
		internal static readonly AttachedProperty<string?> ExcerptProperty =
			AvaloniaProperty.RegisterAttached<SearchTextBlock, Control, string?> ("Excerpt", inherits: true);

		/// <summary>
		/// Identifies the unformatted field supplied by the row binding.
		/// </summary>
		public static readonly StyledProperty<string?> SourceTextProperty =
			AvaloniaProperty.Register<SearchTextBlock, string?> (nameof (SourceText));

		/// <summary>
		/// Gets or sets the unformatted field independently of the generated inline runs.
		/// </summary>
		public string? SourceText {
			get { return GetValue (SourceTextProperty); }
			set { SetValue (SourceTextProperty, value); }
		}

		/// <summary>
		/// Identifies the message field to highlight.
		/// </summary>
		public static readonly StyledProperty<SearchTerm> FieldProperty =
			AvaloniaProperty.Register<SearchTextBlock, SearchTerm> (nameof (Field), SearchTerm.FromContains);

		/// <summary>
		/// Gets or sets the field displayed by this template. The party template defaults to From.
		/// </summary>
		public SearchTerm Field {
			get { return GetValue (FieldProperty); }
			set { SetValue (FieldProperty, value); }
		}

		/// <summary>
		/// Keeps the standard subject, preview, selection and strike-through styles.
		/// </summary>
		protected override Type StyleKeyOverride => typeof (TextBlock);

		/// <summary>
		/// Refreshes the displayed text when a container is recycled, the preview arrives or the search changes.
		/// </summary>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == SourceTextProperty || change.Property == FieldProperty || change.Property == HighlightsProperty ||
				(change.Property == ExcerptProperty && Field == SearchTerm.BodyContains) ||
				(change.Property == DataContextProperty && Field is SearchTerm.FromContains or SearchTerm.BodyContains))
				UpdateText ();
		}

		void UpdateText ()
		{
			var text = SourceText;
			var highlights = GetValue (HighlightsProperty);

			if (Field == SearchTerm.BodyContains) {
				var entry = DataContext is SearchHit hit ? hit.Entry : DataContext;
				var attachment = entry switch {
					ArchiveRow local => local.MatchingAttachment,
					InboxRow remote => remote.MatchingAttachment,
					_ => null
				};

				if (MessageListView.FormatListText (attachment) is { } name && highlights?.FindAttachment (name) is { } ranges) {
					Classes.Remove ("emptyPreview");
					ShowMatches (name, ranges, "Attachment: ");
					return;
				}

				if (GetValue (ExcerptProperty) is { } excerpt && highlights?.NeedsBodyExcerpt (text) == true)
					text = MessageListView.FormatListText (excerpt);

				Classes.Set ("emptyPreview", string.IsNullOrEmpty (text));
			}

			if (highlights == null || string.IsNullOrEmpty (text)) {
				Inlines = null;
				Text = text;
				return;
			}

			// SenderBadge passes through sender entries but wraps the To label for outgoing folders.
			var field = Field == SearchTerm.FromContains && DataContext is not IFolderEntry ? SearchTerm.ToContains : Field;
			var (display, matches) = highlights.Find (field, text);

			ShowMatches (display, matches);
		}

		void ShowMatches (string display, IReadOnlyList<(int Start, int Length)> matches, string prefix = "")
		{
			if (matches.Count == 0) {
				Inlines = null;
				Text = prefix + display;
				return;
			}

			int offset = 0;

			Text = null;
			Inlines = new InlineCollection ();

			if (prefix.Length != 0)
				Inlines.Add (new Run (prefix));

			foreach (var (start, length) in matches) {
				if (start > offset)
					Inlines.Add (new Run (display[offset..start]));

				var run = new Run (display.Substring (start, length));

				// Attach the run before looking up resources so it inherits the current palette immediately.
				Inlines.Add (run);
				run.Bind (TextElement.BackgroundProperty, run.GetResourceObservable ("SearchHighlight"));
				run.Bind (TextElement.ForegroundProperty, run.GetResourceObservable ("SearchHighlightText"));
				offset = start + length;
			}

			if (offset < display.Length)
				Inlines.Add (new Run (display[offset..]));
		}
	}
}
