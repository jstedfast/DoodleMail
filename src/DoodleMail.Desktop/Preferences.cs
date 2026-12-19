// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DoodleMail.Storage;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects the text size and row spacing of the message list and folder tree.
	/// </summary>
	internal enum ListDensity { Small, Medium, Large }

	/// <summary>
	/// Selects what appears beside each sender in the message list.
	/// </summary>
	internal enum SenderDisplay { SenderImages, Checkboxes, NameOnly }

	/// <summary>
	/// Selects an ungrouped list, flat conversations, or indented reply threads.
	/// </summary>
	internal enum MessageGrouping { None, Conversation, Thread }

	/// <summary>
	/// Controls where the message list shows an available preview and how many lines it uses.
	/// </summary>
	internal enum PreviewLayout { PaneBased, Off, Inline, OneLine, TwoLines }

	/// <summary>
	/// Selects how ordinary paste treats formatted clipboard text in an HTML message.
	/// </summary>
	internal enum HtmlPasteMode { TextOnly, MergeFormatting, KeepSourceFormatting }

	/// <summary>
	/// Selects which neighboring message to open after moving the displayed message.
	/// </summary>
	internal enum AfterMove { None, Next, Previous }

	/// <summary>
	/// Selects the desktop interface palette without changing message formatting.
	/// </summary>
	internal enum AppearanceMode { System, Light, Dark }

	/// <summary>
	/// Selects the accent for interface actions and navigation independently of the appearance mode.
	/// </summary>
	internal enum AccentColorChoice { Blue, Orange, Red, Green, Purple, Pink }

	/// <summary>
	/// Determines when selecting a single message marks it as read.
	/// </summary>
	internal enum AutoReadMode { Immediately, AfterDelay, Never, OnSelectionChange }

	/// <summary>
	/// Selects whether responding to incoming read-receipt requests requires confirmation.
	/// </summary>
	internal enum ReadReceiptPolicy { Ask, Always, Never }

	/// <summary>
	/// Stores a reader or composer font preference.
	/// </summary>
	/// <remarks>
	/// Size is stored in typographic points rather than WPF device-independent units, so the preference can also be expressed as a CSS point size.
	/// </remarks>
	/// <param name="Family">Typeface family name.</param>
	/// <param name="Points">Font size in typographic points.</param>
	internal sealed record MailFont (string Family, double Points)
	{
		/// <summary>
		/// Font sizes, in typographic points, offered for reading and composing and accepted in saved preferences.
		/// </summary>
		internal static readonly double[] Sizes = [8, 9, 10, 10.5, 11, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 72];

		/// <summary>
		/// Formats a font family for insertion in a reader stylesheet.
		/// </summary>
		/// <remarks>
		/// Quotes the family as a CSS string, escapes delimiters and less-than signs, and appends a generic fallback.
		/// </remarks>
		/// <param name="name">Font family name from the typography preferences.</param>
		/// <returns>A font-family value ending with sans-serif.</returns>
		internal static string CssFamily (string name)
		{
			return "'" + name.Replace ("\\", "\\\\").Replace ("'", "\\'").Replace ("<", "\\3c ") + "',sans-serif";
		}

		/// <summary>
		/// Gets whether the font can be used as a saved mail preference.
		/// </summary>
		/// <remarks>
		/// Checks the family text and the supported point sizes, not whether the typeface is installed.
		/// </remarks>
		/// <value>True for a nonblank family of at most 256 characters without controls and a supported size.</value>
		internal bool IsValid {
			get {
				return !string.IsNullOrWhiteSpace (Family) && Family.Length <= 256 && !Family.Any (char.IsControl) && Sizes.Contains (Points);
			}
		}
	}

	/// <summary>
	/// Stores font choices and when to apply them over an HTML message's styling.
	/// </summary>
	/// <remarks>
	/// Plain text uses the reading font. In HTML mail the author’s family and size are preserved unless their respective override is enabled.
	/// </remarks>
	/// <param name="Reading">The font used to display message text.</param>
	/// <param name="Composing">The preferred composer font.</param>
	/// <param name="OverrideHtmlFamily">Whether to replace the author's font family for HTML mail.</param>
	/// <param name="OverrideHtmlSize">Whether to replace the author's font size for HTML mail.</param>
	internal sealed record MailTypography (MailFont Reading, MailFont Composing, bool OverrideHtmlFamily, bool OverrideHtmlSize)
	{
		/// <summary>
		/// Selects default reading and composing fonts without overriding authored HTML.
		/// </summary>
		/// <param name="families">Installed font family names.</param>
		/// <returns>Typography with an 11-point composer font, preferring Aptos, then Calibri, then Segoe UI.</returns>
		internal static MailTypography CreateDefault (IReadOnlyCollection<string> families)
		{
			var family = families.Contains ("Aptos") ? "Aptos" : families.Contains ("Calibri") ? "Calibri" : "Segoe UI";

			return new MailTypography (new MailFont ("Consolas", 12), new MailFont (family, 11), false, false);
		}

		/// <summary>
		/// Builds the font declarations to apply to the reader body.
		/// </summary>
		/// <remarks>
		/// Plain text always uses the reading font. For authored HTML the family and size overrides are independent.
		/// </remarks>
		/// <param name="html">Whether the selected MIME body is authored HTML.</param>
		/// <returns>CSS declarations with important priority, or an empty string if neither override applies.</returns>
		internal string ReaderCss (bool html)
		{
			var face = !html || OverrideHtmlFamily ? $"font-family:{MailFont.CssFamily (Reading.Family)}!important;" : "";
			var size = !html || OverrideHtmlSize ? FormattableString.Invariant ($"font-size:{Reading.Points}pt!important;") : "";
			return face + size;
		}
	}

	/// <summary>
	/// Identifies a folder's saved sort preference and default ordering field.
	/// </summary>
	/// <remarks>
	/// Local and remote folders have separate preference keys. A folder's default field remains available when the user has not saved an explicit ordering.
	/// </remarks>
	/// <param name="Key">Settings key scoped to the local or account folder.</param>
	/// <param name="DefaultField">Field to use when no valid override is stored.</param>
	internal sealed record FolderSortPreference (string Key, MailSortField DefaultField)
	{
		/// <summary>
		/// Stores the JSON representation of a folder sort override.
		/// </summary>
		/// <remarks>
		/// Storing the field name and direction separately distinguishes descending order from the choice of which metadata to sort.
		/// </remarks>
		/// <param name="Field">Sort field stored by enum name rather than numeric value.</param>
		/// <param name="Descending">Whether to reverse the field's order.</param>
		internal sealed record SavedSort (string Field, bool Descending);

		/// <summary>
		/// Identifies sort preferences for a local archive folder.
		/// </summary>
		/// <remarks>
		/// Keys use the numeric ID instead of the display name, so renaming the folder does not change its preference key.
		/// </remarks>
		/// <param name="id">Local folder identifier.</param>
		/// <returns>The folder-specific key and default date sort field.</returns>
		internal static FolderSortPreference Local (long id)
		{
			return new FolderSortPreference (FormattableString.Invariant ($"folderSort/local/{id}"), MailSortField.Date);
		}

		/// <summary>
		/// Identifies sort preferences for an account folder.
		/// </summary>
		/// <remarks>
		/// Account IDs isolate folders with the same name. POP3 defaults to date order; other accounts default to mailbox order.
		/// </remarks>
		/// <param name="account">Account owning the folder.</param>
		/// <param name="folder">Folder name used to scope the setting within the account.</param>
		/// <returns>The folder-specific key and default sort field.</returns>
		internal static FolderSortPreference Account (MailAccount account, string folder)
		{
			return new FolderSortPreference ($"folderSort/account/{account.Id:D}/{folder}", account.Provider == MailHost.Pop3 ? MailSortField.Date : MailSortField.Index);
		}

		/// <summary>
		/// Reads this folder's saved sort override.
		/// </summary>
		/// <remarks>
		/// Unrecognized field names are ignored rather than interpreted as a new ordering. The caller supplies its default when no override is returned.
		/// </remarks>
		/// <param name="preferences">Settings file to inspect.</param>
		/// <returns>The saved field and direction, or null if absent, unreadable, or invalid.</returns>
		internal (MailSortField Field, bool Descending)? Read (Preferences preferences)
		{
			var sort = preferences.Get<SavedSort> (Key);

			if (sort == null)
				return null;

			if (sort.Field != null && Enum.IsDefined (typeof (MailSortField), sort.Field))
				return (Enum.Parse<MailSortField> (sort.Field), sort.Descending);

			Trace.TraceWarning ("Invalid folder sort preference; using the default sort.");

			return null;
		}

		/// <summary>
		/// Stores or clears the sort override for this folder.
		/// </summary>
		/// <remarks>
		/// A null field removes the preference entirely, so a future read can follow the folder default.
		/// </remarks>
		/// <param name="preferences">Settings file to update.</param>
		/// <param name="field">Sort field, or null to clear the override.</param>
		/// <param name="descending">Direction used when saving a field.</param>
		/// <exception cref="IOException">
		/// The settings file is malformed or could not be updated.
		/// </exception>
		internal void Save (Preferences preferences, MailSortField? field, bool descending)
		{
			preferences.Set (Key, field.HasValue ? new SavedSort (field.Value.ToString (), descending) : null);
		}
	}

	/// <summary>
	/// Stores a window's restored size in device-independent pixels.
	/// </summary>
	/// <param name="Width">Restored width.</param>
	/// <param name="Height">Restored height.</param>
	internal sealed record WindowDimensions (double Width, double Height);

	/// <summary>
	/// Persists message list column proportions so the table can scale to a different viewport width.
	/// </summary>
	/// <remarks>
	/// Only the sender and receipt-time proportions are stored; the subject uses the remaining width after the view is resized.
	/// </remarks>
	/// <param name="From">Fraction of viewport width assigned to the sender.</param>
	/// <param name="Received">Fraction assigned to receipt time; the subject takes the remainder.</param>
	internal sealed record MessageColumnWidths (double From, double Received);

	/// <summary>
	/// Selects the field the People workspace sorts contacts by.
	/// </summary>
	internal enum ContactSortField { FirstName, LastName, Company, RecentlyAdded }

	/// <summary>
	/// Stores the People workspace's contact order.
	/// </summary>
	/// <param name="Field">Field to sort by.</param>
	/// <param name="Descending">Whether to reverse the order.</param>
	internal sealed record ContactSort (ContactSortField Field, bool Descending);

	/// <summary>
	/// Generates the serialization code for every type stored in settings.json, so preferences work without runtime reflection.
	/// </summary>
	/// <remarks>
	/// <see cref="Preferences.Get{T}"/> and <see cref="Preferences.Set{T}"/> only accept types listed here.
	/// </remarks>
	[JsonSourceGenerationOptions (PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, RespectRequiredConstructorParameters = true)]
	[JsonSerializable (typeof (bool))]
	[JsonSerializable (typeof (bool?))]
	[JsonSerializable (typeof (int))]
	[JsonSerializable (typeof (int?))]
	[JsonSerializable (typeof (string))]
	[JsonSerializable (typeof (string[]))]
	[JsonSerializable (typeof (List<string>))]
	[JsonSerializable (typeof (Dictionary<string, string[]>))]
	[JsonSerializable (typeof (MailTypography))]
	[JsonSerializable (typeof (MailSignature[]))]
	[JsonSerializable (typeof (FolderSortPreference.SavedSort))]
	[JsonSerializable (typeof (WindowDimensions))]
	[JsonSerializable (typeof (MessageColumnWidths))]
	[JsonSerializable (typeof (ContactSort))]
	[JsonSerializable (typeof (JsonObject))]
	[JsonSerializable (typeof (JsonArray))]
	internal sealed partial class PreferencesJson : JsonSerializerContext
	{
	}

	/// <summary>
	/// Stores the user-visible signature name and its formatted HTML fragment.
	/// </summary>
	internal sealed record MailSignature (string Name, string Html)
	{
		/// <summary>
		/// Gets the embedded picture payloads referenced by <c>cid:</c> URLs in the HTML body.
		/// </summary>
		public ComposerPicture[] Pictures { get; init; } = [];

		/// <summary>
		/// Gets whether a new blank message starts with this signature, regardless of its sending account.
		/// </summary>
		public bool DefaultForNewMessages { get; init; }

		/// <summary>
		/// Gets whether replies and forwards start with this signature above the original message.
		/// </summary>
		public bool DefaultForResponses { get; init; }
	}

	/// <summary>
	/// Reads and persists desktop preferences in a JSON settings file.
	/// </summary>
	/// <remarks>
	/// Missing settings can fall back to defaults. Writes preserve unrelated keys and do not replace malformed JSON.
	/// </remarks>
	internal sealed class Preferences
	{
		readonly string path;
		JsonObject? batch;

		/// <summary>
		/// Gets or saves the automatic read policy independently of the preferred delay.
		/// </summary>
		internal AutoReadMode AutomaticRead {
			get {
				var saved = Get<string> ("autoReadMode");

				if (saved == null)
					return Get<int?> ("autoReadSeconds") == 0 ? AutoReadMode.Never : AutoReadMode.AfterDelay;

				if (Enum.TryParse<AutoReadMode> (saved, out var mode) && Enum.IsDefined (mode))
					return mode;

				Trace.TraceWarning ("Unknown automatic read mode; using the delayed policy.");
				return AutoReadMode.AfterDelay;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("autoReadMode", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves whether the Unread filter requires an explicit command to mark a message as read.
		/// </summary>
		internal bool KeepUnreadInFilter {
			get => Get<bool?> ("keepUnreadInFilter") ?? true;
			set => Set ("keepUnreadInFilter", value);
		}

		/// <summary>
		/// Gets or saves whether successful message moves, deletions and archives appear in the status bar.
		/// </summary>
		internal bool ShowActionConfirmations {
			get => Get<bool?> ("showActionConfirmations") ?? true;
			set => Set ("showActionConfirmations", value);
		}

		/// <summary>
		/// Gets the exact image hosts that may be contacted automatically, in display order.
		/// </summary>
		internal string[] TrustedImageHosts => (Get<string[]> ("trustedImageHosts") ?? [])
			.Where (host => !string.IsNullOrWhiteSpace (host)).Distinct (StringComparer.OrdinalIgnoreCase).Order (StringComparer.OrdinalIgnoreCase).ToArray ();

		/// <summary>
		/// Updates only the specified image permissions, preserving unrelated changes made since the editor opened.
		/// </summary>
		/// <returns>The resulting list of allowed hosts.</returns>
		internal string[] ChangeTrustedImageHosts (IEnumerable<string> added, IEnumerable<string> removed)
		{
			var comparer = StringComparer.OrdinalIgnoreCase;
			var hosts = TrustedImageHosts.Union (added, comparer).Except (removed, comparer).Order (comparer).ToArray ();

			Set ("trustedImageHosts", hosts);
			return hosts;
		}

		/// <summary>
		/// Gets or saves whether newly composed messages require S/MIME encryption by default.
		/// </summary>
		internal bool EncryptByDefault {
			get => Get<bool> ("encryptByDefault");
			set => Set ("encryptByDefault", value);
		}

		/// <summary>
		/// Gets or saves whether the composer may automatically encrypt when all recipients prefer encryption.
		/// </summary>
		internal bool AutoEncryptOpenPgp {
			get => Get<bool> ("autoEncryptOpenPgp");
			set => Set ("autoEncryptOpenPgp", value);
		}

		/// <summary>
		/// Gets or saves whether newly composed messages require an S/MIME digital signature by default.
		/// </summary>
		internal bool SignByDefault {
			get => Get<bool> ("signByDefault");
			set => Set ("signByDefault", value);
		}

		/// <summary>
		/// Gets or saves the query syntax for folder searches across all accounts. Defaults to Gmail.
		/// </summary>
		internal SearchSyntax SearchSyntax {
			get {
				var name = Get<string> ("searchSyntax");

				if (name == null)
					return SearchSyntax.Gmail;

				if (Enum.TryParse<SearchSyntax> (name, out var syntax) && Enum.IsDefined (syntax))
					return syntax;

				Trace.TraceWarning ("Unknown search syntax; using Gmail.");
				return SearchSyntax.Gmail;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("searchSyntax", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the incoming receipt policy, requiring consent by default.
		/// </summary>
		internal ReadReceiptPolicy ReadReceipts {
			get {
				var name = Get<string> ("readReceipts");

				if (name == null)
					return ReadReceiptPolicy.Ask;
				if (Enum.TryParse<ReadReceiptPolicy> (name, out var policy) && Enum.IsDefined (policy))
					return policy;
				Trace.TraceWarning ("Unknown read receipt policy; requiring confirmation.");
				return ReadReceiptPolicy.Ask;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));
				Set ("readReceipts", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the time a single unread message must stay selected in delayed mode.
		/// </summary>
		/// <value>One through 86400 seconds. The default is five seconds.</value>
		internal int AutoReadSeconds {
			get {
				int seconds = Get<int?> ("autoReadSeconds") ?? 5;

				if (seconds == 0)
					return 5;

				if (seconds is >= 1 and <= 86400)
					return seconds;

				Trace.TraceWarning ("Invalid automatic read delay; using five seconds.");
				return 5;
			}
			set {
				ArgumentOutOfRangeException.ThrowIfNegativeOrZero (value);
				ArgumentOutOfRangeException.ThrowIfGreaterThan (value, 86400);
				Set ("autoReadSeconds", value);
			}
		}

		/// <summary>
		/// Gets or saves the interface appearance, following Windows when no override is stored.
		/// </summary>
		internal AppearanceMode Appearance {
			get {
				var name = Get<string> ("appearance");

				if (name == null)
					return AppearanceMode.System;

				if (Enum.TryParse<AppearanceMode> (name, out var mode) && Enum.IsDefined (mode))
					return mode;

				Trace.TraceWarning ("Unknown appearance mode; following Windows.");
				return AppearanceMode.System;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("appearance", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the interface accent, using Blue for the former Neutral choice or when no supported color is selected.
		/// </summary>
		internal AccentColorChoice AccentColor {
			get {
				var name = Get<string> ("accentColor");

				if (name is null)
					return AccentColorChoice.Blue;

				if (Enum.TryParse<AccentColorChoice> (name, out var color) && Enum.IsDefined (color))
					return color;

				Trace.TraceWarning ("Unknown accent color; using Blue.");
				return AccentColorChoice.Blue;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("accentColor", value.ToString ());
			}
		}

		/// <summary>
		/// Gets the date patterns offered in Settings, in display order with the default first.
		/// </summary>
		internal static IReadOnlyList<string> ReceivedDatePatterns { get; } = ["yyyy-MM-dd", "M/d/yyyy", "M/d/yy", "dd-MMM-yy", "yy/MM/dd", "MM/dd/yy", "MM/dd/yyyy"];

		static bool IsSupportedDatePattern (string pattern)
		{
			// Earlier versions also offered two day-first formats.
			return pattern is "d/M/yyyy" or "d MMM yyyy" || ReceivedDatePatterns.Contains (pattern);
		}

		/// <summary>
		/// Gets or saves the full-date pattern for message-list rows outside the recent window.
		/// </summary>
		internal string ReceivedDatePattern {
			get {
				var pattern = Get<string> ("receivedDatePattern");

				if (pattern != null && !IsSupportedDatePattern (pattern)) {
					Trace.TraceWarning ("Unknown received date format; using year-month-day.");
					return ReceivedDatePatterns[0];
				}

				return pattern ?? ReceivedDatePatterns[0];
			}
			set {
				if (!IsSupportedDatePattern (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("receivedDatePattern", value);
			}
		}

		/// <summary>
		/// Gets or saves whether new Inbox arrivals show a desktop notification. The default is off.
		/// </summary>
		internal bool DesktopMailNotifications {
			get => Get<bool> ("desktopMailNotifications");
			set => Set ("desktopMailNotifications", value);
		}

		/// <summary>
		/// Gets or saves the message-list grouping mode. The default is an ungrouped list.
		/// </summary>
		internal MessageGrouping ListGrouping {
			get {
				var name = Get<string> ("messageGrouping");

				if (name == null)
					return MessageGrouping.None;

				if (Enum.TryParse<MessageGrouping> (name, out var grouping) && Enum.IsDefined (grouping))
					return grouping;

				Trace.TraceWarning ("Unknown message grouping; using an ungrouped list.");
				return MessageGrouping.None;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("messageGrouping", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the reading-pane presentation independently of message-list order.
		/// </summary>
		internal bool ShowReaderConversation {
			get => Get<bool?> ("showReaderConversation") ?? true;
			set => Set ("showReaderConversation", value);
		}

		/// <summary>
		/// Gets or saves whether the newest message appears first in the conversation reader.
		/// </summary>
		internal bool ReaderNewestOnTop {
			get => Get<bool?> ("readerNewestOnTop") ?? true;
			set => Set ("readerNewestOnTop", value);
		}

		/// <summary>
		/// Gets or saves whether the ungrouped, date-sorted message list shows day headings.
		/// </summary>
		internal bool ShowDateHeaders {
			get => Get<bool> ("showDateHeaders");
			set => Set ("showDateHeaders", value);
		}

		/// <summary>
		/// Gets or saves whether message rows offer a button to toggle their read state.
		/// </summary>
		internal bool ShowReadQuickAction {
			get => Get<bool> ("showReadQuickAction");
			set => Set ("showReadQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether hovering over a message offers a folder picker for moving it.
		/// </summary>
		internal bool ShowMoveQuickAction {
			get => Get<bool> ("showMoveQuickAction");
			set => Set ("showMoveQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether the list offers a follow-up flag button. Existing flags remain visible.
		/// </summary>
		internal bool ShowFlagQuickAction {
			get => Get<bool?> ("showFlagQuickAction") ?? true;
			set => Set ("showFlagQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether hovering over a message offers the folder's Delete action.
		/// </summary>
		internal bool ShowDeleteQuickAction {
			get => Get<bool?> ("showDeleteQuickAction") ?? true;
			set => Set ("showDeleteQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether hovering over a message offers the folder's Archive action.
		/// </summary>
		internal bool ShowArchiveQuickAction {
			get => Get<bool> ("showArchiveQuickAction");
			set => Set ("showArchiveQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether the folder pane shows favorite shortcuts, independently of their membership and order.
		/// </summary>
		internal bool ShowFavorites {
			get => Get<bool?> ("showFavorites") ?? true;
			set => Set ("showFavorites", value);
		}

		/// <summary>
		/// Gets or saves whether to display sibling mailboxes alphabetically instead of in their custom order.
		/// </summary>
		internal bool SortFoldersAlphabetically {
			get => Get<bool> ("sortFoldersAlphabetically");
			set => Set ("sortFoldersAlphabetically", value);
		}

		/// <summary>
		/// Gets or saves whether a composer opens with the Bcc field visible even when it is empty.
		/// </summary>
		internal bool AlwaysShowBcc {
			get => Get<bool> ("alwaysShowBcc");
			set => Set ("alwaysShowBcc", value);
		}

		/// <summary>
		/// Gets or saves the HTML composer paste default, independent of explicit Paste menu choices.
		/// </summary>
		internal HtmlPasteMode DefaultHtmlPaste {
			get {
				var name = Get<string> ("defaultHtmlPaste");

				if (name == null)
					return HtmlPasteMode.TextOnly;

				if (Enum.TryParse<HtmlPasteMode> (name, out var mode) && Enum.IsDefined (mode))
					return mode;

				Trace.TraceWarning ("Unknown HTML paste mode; using text only.");
				return HtmlPasteMode.TextOnly;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("defaultHtmlPaste", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves whether the composer shows the From selector even when its only account is selected.
		/// </summary>
		internal bool AlwaysShowFrom {
			get => Get<bool> ("alwaysShowFrom");
			set => Set ("alwaysShowFrom", value);
		}

		/// <summary>
		/// Gets or saves whether to offer a spelling review before sending or scheduling a message.
		/// </summary>
		internal bool CheckSpellingBeforeSending {
			get => Get<bool> ("checkSpellingBeforeSending");
			set => Set ("checkSpellingBeforeSending", value);
		}

		/// <summary>
		/// Gets or saves whether to warn before sending a message that mentions an attachment but has none.
		/// </summary>
		internal bool WarnMissingAttachment {
			get => Get<bool> ("warnMissingAttachment");
			set => Set ("warnMissingAttachment", value);
		}

		/// <summary>
		/// Gets or saves whether typing a comma after a complete recipient commits it in the composer.
		/// </summary>
		internal bool UseCommaRecipientSeparator {
			get => Get<bool?> ("useCommaRecipientSeparator") ?? true;
			set => Set ("useCommaRecipientSeparator", value);
		}

		/// <summary>
		/// Gets or saves whether the subject appears before the sender in the message list, independently of sorting.
		/// </summary>
		internal bool SubjectFirst {
			get => Get<bool> ("subjectFirst");
			set => Set ("subjectFirst", value);
		}

		/// <summary>
		/// Gets or saves whether People list rows display the family name before the given name.
		/// </summary>
		internal bool ContactLastNameFirst {
			get => Get<bool> ("contactLastNameFirst");
			set => Set ("contactLastNameFirst", value);
		}

		/// <summary>
		/// Gets or saves the reading pane action after a successful single-message move or deletion.
		/// </summary>
		internal AfterMove AfterMovingMessage {
			get {
				var name = Get<string> ("afterMovingMessage");

				if (name == null)
					return AfterMove.None;

				if (Enum.TryParse<AfterMove> (name, out var action) && Enum.IsDefined (action))
					return action;

				Trace.TraceWarning ("Unknown after-move action; leaving the reader empty.");
				return AfterMove.None;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("afterMovingMessage", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the preview layout. The default follows the reading pane position.
		/// </summary>
		internal PreviewLayout ListPreviewLayout {
			get {
				var name = Get<string> ("listPreviewLayout");

				if (name == null)
					return PreviewLayout.PaneBased;

				if (Enum.TryParse<PreviewLayout> (name, out var layout) && Enum.IsDefined (layout))
					return layout;

				Trace.TraceWarning ("Unknown preview layout; using pane-based previews.");
				return PreviewLayout.PaneBased;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("listPreviewLayout", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the message list's leading visual independently of photo-provider consent.
		/// </summary>
		internal SenderDisplay ListSenderDisplay {
			get {
				var name = Get<string> ("listSenderDisplay");

				if (name == null)
					return SenderDisplay.SenderImages;

				if (Enum.TryParse<SenderDisplay> (name, out var display) && Enum.IsDefined (display))
					return display;

				Trace.TraceWarning ("Unknown sender display; using sender images.");
				return SenderDisplay.SenderImages;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("listSenderDisplay", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves whether desktop mail alerts play the Windows new mail sound. The default is silent.
		/// </summary>
		internal bool PlayMailSound {
			get => Get<bool> ("playMailSound");
			set => Set ("playMailSound", value);
		}

		/// <summary>
		/// Gets or saves whether new Inbox arrivals show a taskbar envelope. The default is on.
		/// </summary>
		internal bool TaskbarEnvelope {
			get => Get<bool?> ("taskbarEnvelope") ?? true;
			set => Set ("taskbarEnvelope", value);
		}

		/// <summary>
		/// Gets the clock patterns offered for recent message-list timestamps in display order.
		/// </summary>
		internal static IReadOnlyList<string> ReceivedTimePatterns { get; } = ["HH:mm", "H:mm", "h:mm tt", "hh:mm tt"];

		/// <summary>
		/// Gets or saves the recent timestamp pattern, honoring the old clock preference until a pattern is selected.
		/// </summary>
		internal string ReceivedTimePattern {
			get {
				var pattern = Get<string> ("receivedTimePattern");

				if (pattern == null)
					return Get<bool> ("use24HourTime") ? "HH:mm" : "h:mm tt";

				if (ReceivedTimePatterns.Contains (pattern))
					return pattern;

				Trace.TraceWarning ("Unknown received time format; using the default 12-hour clock.");
				return "h:mm tt";
			}
			set {
				if (!ReceivedTimePatterns.Contains (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("receivedTimePattern", value);
			}
		}

		/// <summary>
		/// Gets or saves the list density, using Medium when no recognized preset is stored.
		/// </summary>
		internal ListDensity Density {
			get {
				switch (Get<string> ("listDensity")) {
				case "Small": return ListDensity.Small;
				case "Large": return ListDensity.Large;
				case "Medium":
				case null: return ListDensity.Medium;
				default:
					Trace.TraceWarning ("Unknown list density; using Medium.");
					return ListDensity.Medium;
				}
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("listDensity", value.ToString ());
			}
		}

		/// <summary>
		/// Selects the settings file without opening it.
		/// </summary>
		/// <remarks>
		/// Reads load the current contents on demand, and writes create the containing directory when needed.
		/// </remarks>
		/// <param name="path">Path to the JSON file, including its directory.</param>
		public Preferences (string path)
		{
			this.path = path;
		}

		/// <summary>
		/// Preferences backed by the current user's DoodleMail settings file in local application data.
		/// </summary>
		internal static readonly Preferences User = new Preferences (Path.Combine (
			Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "settings.json"));
		static readonly JsonSerializerOptions options = PreferencesJson.Default.Options;

		static JsonTypeInfo<T> TypeInfo<T> ()
		{
			return (JsonTypeInfo<T>) options.GetTypeInfo (typeof (T));
		}

		/// <summary>
		/// Gets or sets the fallback typography for this installation, without changing saved preferences.
		/// </summary>
		internal MailTypography DefaultTypography { get; set; } = MailTypography.CreateDefault ([]);

		/// <summary>
		/// Gets or saves the fonts and override settings for displaying and composing mail.
		/// </summary>
		/// <remarks>
		/// Reading falls back to the full default typography if either saved font is missing or invalid.
		/// </remarks>
		/// <value>Reading and composing fonts and the independent HTML family and size overrides.</value>
		/// <exception cref="IOException">
		/// The settings file could not be updated.
		/// </exception>
		internal MailTypography Typography {
			get {
				var saved = Get<MailTypography> ("mailTypography");

				if (saved == null)
					return DefaultTypography;

				if (saved.Reading?.IsValid == true && saved.Composing?.IsValid == true)
					return saved;

				Trace.TraceWarning ("Invalid mail font preference; using the default fonts.");

				return DefaultTypography;
			}
			set {
				Set ("mailTypography", value);
			}
		}

		/// <summary>
		/// Gets or saves the preferred body format for new messages.
		/// </summary>
		/// <remarks>
		/// Only HTML and plain text have persisted representations. Missing or unknown saved values read back as HTML.
		/// </remarks>
		/// <value>The preferred MimeKit text format.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// An unsupported text format was supplied to the setter.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file could not be updated.
		/// </exception>
		internal TextFormat DefaultComposeFormat {
			get {
				switch (Get<string> ("defaultComposeFormat")) {
				case null:
				case "html": return TextFormat.Html;
				case "plain": return TextFormat.Plain;
				default:
					Trace.TraceWarning ("Unsupported new message format; using HTML.");
					return TextFormat.Html;
				}
			}
			set {
				switch (value) {
				case TextFormat.Html: Set ("defaultComposeFormat", "html"); break;
				case TextFormat.Plain: Set ("defaultComposeFormat", "plain"); break;
				default: throw new ArgumentOutOfRangeException (nameof (value));
				}
			}
		}

		/// <summary>
		/// Gets or sets whether typing a space after an English ordinal superscripts its suffix in rich text.
		/// </summary>
		internal bool SuperscriptOrdinals {
			get => Get<bool?> ("superscriptOrdinals") ?? true;
			set => Set ("superscriptOrdinals", value);
		}

		/// <summary>
		/// Gets or sets whether typing two hyphens inserts an em dash in either message body editor.
		/// </summary>
		internal bool ReplaceHyphens {
			get => Get<bool?> ("replaceHyphens") ?? true;
			set => Set ("replaceHyphens", value);
		}

		/// <summary>
		/// Gets or sets whether a typed space converts common fractions to single characters in either body editor.
		/// </summary>
		internal bool ReplaceFractions {
			get => Get<bool?> ("replaceFractions") ?? true;
			set => Set ("replaceFractions", value);
		}

		/// <summary>
		/// Gets or sets whether a typed bullet marker and space start a list in the HTML composer.
		/// </summary>
		internal bool AutomaticBullets {
			get => Get<bool?> ("automaticBullets") ?? true;
			set => Set ("automaticBullets", value);
		}

		/// <summary>
		/// Gets or sets whether typing "1." and a space starts a numbered list in the HTML composer.
		/// </summary>
		internal bool AutomaticNumbering {
			get => Get<bool?> ("automaticNumbering") ?? true;
			set => Set ("automaticNumbering", value);
		}

		/// <summary>
		/// Gets or sets whether pressing Enter after three hyphens creates a divider in HTML mail.
		/// </summary>
		internal bool AutomaticLines {
			get => Get<bool?> ("automaticLines") ?? true;
			set => Set ("automaticLines", value);
		}

		/// <summary>
		/// Gets or sets whether typed emoji names show suggestions in either body editor.
		/// </summary>
		internal bool SuggestEmoji {
			get => Get<bool?> ("suggestEmoji") ?? true;
			set => Set ("suggestEmoji", value);
		}

		JsonObject Load ()
		{
			if (batch != null)
				return batch;

			try {
				// Unlike File.Exists, Attributes distinguishes a missing file from an access error.
				if ((int) new FileInfo (path).Attributes == -1)
					return new JsonObject ();

				using var file = File.OpenRead (path);

				return JsonNode.Parse (file, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
					?? throw new JsonException ("Expected a settings object.");
			} catch (FileNotFoundException) {
				return new JsonObject ();
			} catch (DirectoryNotFoundException) {
				return new JsonObject ();
			}
		}

		/// <summary>
		/// Gets or replaces the named signatures shared by this user's accounts.
		/// </summary>
		/// <remarks>
		/// A missing collection is empty. Do not treat unreadable saved signatures as an empty collection that can be overwritten.
		/// </remarks>
		internal MailSignature[] Signatures {
			get {
				try {
					var signatures = Load ()["signatures"]?.Deserialize (PreferencesJson.Default.MailSignatureArray) ?? [];
					var names = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

					foreach (var signature in signatures) {
						if (signature == null || string.IsNullOrWhiteSpace (signature.Name) || string.IsNullOrEmpty (signature.Html) || !names.Add (signature.Name))
							throw new IOException ("Invalid saved signatures.");

						if (signature.Pictures == null || signature.Pictures.Any (p => p == null || p.Bytes is not { Length: > 0 and <= ComposerPicture.MaxBytes } ||
							p.Subtype is not ("png" or "jpeg" or "gif")))
							throw new IOException ("Invalid saved signature picture.");
					}

					if (signatures.Count (s => s.DefaultForNewMessages) > 1)
						throw new IOException ("Multiple signatures are marked as the default for new messages.");

					if (signatures.Count (s => s.DefaultForResponses) > 1)
						throw new IOException ("Multiple signatures are marked as the default for replies and forwards.");

					return signatures;
				} catch (JsonException ex) {
					throw new IOException ("Cannot read saved signatures.", ex);
				}
			}
			set { Set ("signatures", value); }
		}

		/// <summary>
		/// Reads one typed value from the JSON settings object.
		/// </summary>
		/// <remarks>
		/// A missing key, incompatible JSON, or an inaccessible file yields the type's default value; the caller chooses any application-specific fallback.
		/// </remarks>
		/// <typeparam name="T">Type expected for the stored JSON value.</typeparam>
		/// <param name="key">Top-level settings property name.</param>
		/// <returns>The deserialized value, or the default of the requested type.</returns>
		internal T? Get<T> (string key)
		{
			try {
				return Load ()[key] is { } value ? value.Deserialize (TypeInfo<T> ()) : default;
			} catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot read DoodleMail setting {0}: {1}", key, ex.Message);
				return default;
			}
		}

		/// <summary>
		/// Updates or removes one top-level JSON setting.
		/// </summary>
		/// <remarks>
		/// Preserves unrelated properties and writes a sibling file before replacing the destination. Malformed existing JSON is left untouched.
		/// </remarks>
		/// <typeparam name="T">Type of value to serialize.</typeparam>
		/// <param name="key">Top-level settings property name.</param>
		/// <param name="value">Value to persist, or null to remove the property.</param>
		/// <exception cref="IOException">
		/// Existing settings are malformed or a file operation failed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal void Set<T> (string key, T value)
		{
			if (batch == null) {
				Update (edit => edit.Set (key, value));
				return;
			}

			if (value is null)
				batch.Remove (key);
			else
				batch[key] = JsonSerializer.SerializeToNode (value, TypeInfo<T> ());
		}

		/// <summary>
		/// Applies a group of edits to the latest settings in memory and replaces the file only if all edits succeed.
		/// </summary>
		internal void Update (Action<Preferences> change)
		{
			JsonObject settings;

			try {
				settings = Load ();
			} catch (JsonException ex) {
				throw new IOException ("Cannot update malformed settings.json; the file has been preserved.", ex);
			}

			var edit = new Preferences (path) { batch = settings, DefaultTypography = DefaultTypography };

			change (edit);
			settings.Remove ("threaded");
			settings.Remove ("indentConversations");

			var directory = Path.GetDirectoryName (path)!;

			Directory.CreateDirectory (directory);

			var temporary = Path.Combine (directory, Path.GetRandomFileName ());
			var file = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);

			try {
				using (file)
					JsonSerializer.Serialize (file, settings, PreferencesJson.Default.JsonObject);

				File.Move (temporary, path, true);
			} finally {
				File.Delete (temporary);
			}
		}
	}
}
