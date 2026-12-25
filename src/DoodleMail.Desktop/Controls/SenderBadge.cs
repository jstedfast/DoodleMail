// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Data.Converters;
using Avalonia.Media;
using DoodleMail.Storage;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keys a sender photo by mailbox and normalized address, or a saved contact by its address book and identity.
	/// </summary>
	/// <remarks>
	/// A contact ID distinguishes saved cards that share an address and allows a card without an email address to supply a photo.
	/// </remarks>
	/// <param name="AccountId">Account or address book that scopes the lookup, or null if unknown.</param>
	/// <param name="Address">Trimmed, lower-case mailbox address, or an empty string for a card without one.</param>
	/// <param name="ContactId">Saved card identifier, or null for an address-only lookup.</param>
	/// <param name="MessageKey">IMAP cache key or local archive ID for a sender, never the MIME Message-Id. Contacts and recipients have no message key.</param>
	internal sealed record SenderPhotoKey (Guid? AccountId, string Address, string? ContactId = null, Guid? MessageKey = null);

	/// <summary>
	/// Identifies a domain filter, never a mailbox or an individual message. Only cached
	/// artwork for the exact normalized host can replace the label's initial.
	/// </summary>
	internal sealed record DomainBadge (string Label, string Host);

	/// <summary>
	/// Formats a sender address as a display name, initials, or badge color.
	/// </summary>
	/// <remarks>
	/// For a formatted address list, MimeKit's <see cref="InternetAddressList"/> parser
	/// handles quoted display names and groups. The badge uses the first mailbox, preferring
	/// its display name to its address; unparseable sender text is displayed as supplied.
	/// </remarks>
	public sealed class SenderBadge : IValueConverter, IMultiValueConverter
	{
		static readonly IBrush[] Palette = [Brushes.Teal, Brushes.SteelBlue, Brushes.DarkSlateBlue, Brushes.DarkMagenta,
			Brushes.Sienna, Brushes.DarkGreen, Brushes.Indigo, Brushes.Brown];
		readonly ConditionalWeakTable<IFolderEntry, Display> displayed = new ConditionalWeakTable<IFolderEntry, Display> ();
		readonly ConditionalWeakTable<IFolderEntry, Recipient> recipients = new ConditionalWeakTable<IFolderEntry, Recipient> ();

		sealed record Recipient (string Header, string Label, Display Badge, Guid? AccountId);

		/// <summary>
		/// Creates an avatar for a recipient in the composer.
		/// </summary>
		/// <remarks>
		/// Use the parsed mailbox rather than interpreting a list or group name as an email address.
		/// </remarks>
		/// <param name="label">The name or address to use for initials.</param>
		/// <param name="address">The mailbox address, or <see langword="null"/> for a list or group.</param>
		/// <param name="accountId">The sending account whose photo permissions apply, if selected.</param>
		/// <returns>The identity to display with the sender avatar template.</returns>
		internal static object ForRecipient (string label, string? address, Guid? accountId)
		{
			return new Recipient (address ?? label, label, new Display (label, address), accountId);
		}

		static Recipient ParseRecipient (IFolderEntry entry)
		{
			var header = entry is InboxRow inbox ? inbox.Headers.To : ((ArchiveRow) entry).To;
			var label = header;
			var badge = new Display (header, null);

			if (InternetAddressList.TryParse (header, out var addresses) && addresses.Count > 0) {
				label = string.Join (", ", addresses.Select (a => a is MailboxAddress m ? NameOf (m) : a.Name));
				if (addresses.Mailboxes.FirstOrDefault () is { } first)
					badge = new Display (NameOf (first), first.Address);
			}

			return new Recipient (header, string.IsNullOrWhiteSpace (label) ? "(no recipients)" : label, badge, (entry as InboxRow)?.Headers.AccountId);
		}

		/// <summary>
		/// Selects the participant shown by the message list without changing the message's sender.
		/// </summary>
		/// <remarks>
		/// In recipient mode the list uses the To header for the label and its first mailbox for the avatar.
		/// </remarks>
		/// <param name="values">The folder entry followed by a flag requesting the recipients instead of the sender.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>The cached recipient presentation in recipient mode, otherwise the first input or null if absent.</returns>
		object? IMultiValueConverter.Convert (IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
		{
			if (values.FirstOrDefault () is SearchHit hit)
				return hit.Entry;

			return values is [IFolderEntry entry, true] ? recipients.GetValue (entry, ParseRecipient) : values.FirstOrDefault ();
		}

		/// <summary>
		/// Selects the sender label for a parsed MIME mailbox.
		/// </summary>
		/// <remarks>
		/// A missing display name is common in From headers; in that case the address itself identifies the sender.
		/// </remarks>
		/// <param name="mailbox">Mailbox parsed by MimeKit.</param>
		/// <returns>The nonblank display name, or the address.</returns>
		internal static string NameOf (MailboxAddress mailbox)
		{
			return string.IsNullOrWhiteSpace (mailbox.Name) ? mailbox.Address : mailbox.Name;
		}

		static Display ParseSender (string sender)
		{
			if (InternetAddressList.TryParse (sender, out var addresses) && addresses.Mailboxes.FirstOrDefault () is { } mailbox)
				return new Display (NameOf (mailbox), mailbox.Address);

			return new Display (sender, null);
		}

		/// <summary>
		/// Formats a sender filter like the message list, without associating it with a particular message.
		/// </summary>
		/// <param name="header">The original From list or a placeholder for missing metadata.</param>
		/// <param name="accountId">The contributing account, or null for local or shared results.</param>
		/// <returns>The display label and an avatar identity when the header contains a mailbox.</returns>
		internal static (string Label, object? Avatar) ForSender (string header, Guid? accountId)
		{
			var badge = ParseSender (header);
			var label = badge.Format (false, CultureInfo.CurrentCulture);

			return (label, badge.Address == null ? null : new Recipient (header, label, badge, accountId));
		}

		/// <summary>
		/// Caches the sender name and the initials used for its avatar.
		/// </summary>
		/// <remarks>
		/// The name and initials are different presentations of the same sender. The cached initials are recomputed when the formatting culture changes.
		/// </remarks>
		sealed class Display
		{
			readonly string name;
			string? initials;
			CultureInfo? initialsCulture;

			/// <summary>
			/// Gets the parsed mailbox address, never the unparsed sender label.
			/// </summary>
			/// <value>The address used for photo lookup, or null when only a label is available.</value>
			public string? Address { get; }

			/// <summary>
			/// Gets the background used for this sender's initials.
			/// </summary>
			/// <remarks>
			/// The same sender identity maps to the same palette entry across app restarts.
			/// </remarks>
			/// <value>A color derived from the address or name, or dim gray for an empty identity.</value>
			public IBrush Background { get; }

			/// <summary>
			/// Retains the sender label from which avatar initials will be derived.
			/// </summary>
			/// <remarks>
			/// Initials are computed only if an avatar is requested, not when the name is first cached.
			/// </remarks>
			/// <param name="name">Display name, address, or empty string for an unknown sender.</param>
			/// <param name="address">The mailbox address, or null for unparsed sender text.</param>
			public Display (string name, string? address)
			{
				var identity = address ?? name;

				Address = address;
				this.name = name;

				uint hash = 2166136261;

				foreach (char c in identity.AsSpan ().Trim ())
					hash = unchecked ((hash ^ char.ToUpperInvariant (c)) * 16777619);

				Background = string.IsNullOrWhiteSpace (identity) ? Brushes.DimGray : Palette[hash % Palette.Length];
			}

			/// <summary>
			/// Formats the label as a full sender name or as avatar initials.
			/// </summary>
			/// <remarks>
			/// Initials are taken from Unicode text elements rather than individual UTF-16 code units and are uppercased using the requested culture.
			/// </remarks>
			/// <param name="avatar">True to use the first text elements of the first and last words.</param>
			/// <param name="culture">Culture used to uppercase the initials.</param>
			/// <returns>The name or initials; an empty name yields “(unknown sender)” or “?” respectively.</returns>
			public string Format (bool avatar, CultureInfo culture)
			{
				if (!avatar)
					return name.Length == 0 ? "(unknown sender)" : name;

				if (initials == null || !culture.Equals (initialsCulture)) {
					var words = name.Split (' ', StringSplitOptions.RemoveEmptyEntries);

					initials = words.Length == 0 ? "?" : (StringInfo.GetNextTextElement (words[0]) +
						(words.Length > 1 ? StringInfo.GetNextTextElement (words[^1]) : "")).ToUpper (culture);
					initialsCulture = culture;
				}

				return initials;
			}
		}

		/// <summary>
		/// Builds the label, tooltip or avatar for a sender, recipient or contact.
		/// </summary>
		/// <remarks>
		/// Both avatar bindings share the parsed identity with the sender label.
		/// </remarks>
		/// <param name="value">The folder entry, thread row, reader headers, recipient, contact, placeholder or sender text.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Use <c>initials</c>, <c>background</c> or <c>address</c> for the avatar, <c>tooltip</c> for a row's original header, or null for its label.</param>
		/// <param name="culture">Culture for formatting the label.</param>
		/// <returns>The label, header, initials, background brush or photo key. An unavailable photo key yields an empty string.</returns>
		public object? Convert (object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			if (value is SearchHit hit)
				value = hit.Entry;

			if (value is VirtualMessageList.Placeholder placeholder)
				return Equals (parameter, "background") ? Brushes.DimGray : Equals (parameter, "address") ? "" : placeholder.Sender;

			if (value is ConversationRow thread)
				value = thread.Message;

			Display display;

			if (value is DomainBadge domain) {
				if (Equals (parameter, "address"))
					return domain;

				display = new Display (domain.Label, null);
			} else if (value is Recipient recipient) {
				if (parameter == null)
					return recipient.Label;

				if (Equals (parameter, "tooltip"))
					return recipient.Header;

				display = recipient.Badge;
			} else if (value is IFolderEntry entry) {
				if (Equals (parameter, "tooltip"))
					return entry.Sender;

				display = displayed.GetValue (entry, static row => row is InboxRow { Headers: { SenderName: { } name, SenderAddress: { } address } }
					? new Display (name, address) : ParseSender (row.Sender));
			} else if (value is MessageHeaders headers) {
				display = ParseSender (headers.From);
			} else if (value is CachedContact person) {
				display = new Display (person.Name, person.Addresses.FirstOrDefault ());
			} else {
				display = ParseSender (value as string ?? "");
			}

			if (Equals (parameter, "address")) {
				if (value is CachedContact saved)
					return new SenderPhotoKey (saved.AccountId, display.Address?.Trim ().ToLowerInvariant () ?? string.Empty, saved.Id);

				var id = (value as Recipient)?.AccountId ?? (value as InboxRow)?.Headers.AccountId ?? (value as MessageHeaders)?.AccountId;
				var message = value switch {
					InboxRow inbox => inbox.Key,
					ArchiveRow local => local.EmailId,
					MessageHeaders fields => fields.MessageKey,
					_ => null
				};

				return display.Address is { } mailbox ? new SenderPhotoKey (id, mailbox.Trim ().ToLowerInvariant (), MessageKey: message) : string.Empty;
			}

			return Equals (parameter, "background") ? display.Background : display.Format (Equals (parameter, "initials"), culture);
		}

		/// <summary>
		/// Rejects conversion from the display value back to the source.
		/// </summary>
		/// <remarks>
		/// Sender initials and display names are not unique and cannot be converted back into mailbox addresses.
		/// </remarks>
		/// <param name="value">The displayed value; ignored.</param>
		/// <param name="targetType">Binding target type; unused.</param>
		/// <param name="parameter">Optional binding parameter; unused.</param>
		/// <param name="culture">Binding culture; unused.</param>
		/// <returns>This one-way converter does not return a source value.</returns>
		/// <exception cref="NotSupportedException">
		/// This converter only supports display bindings.
		/// </exception>
		public object? ConvertBack (object? value, Type targetType, object? parameter, CultureInfo culture)
		{
			throw new NotSupportedException ();
		}
	}
}
