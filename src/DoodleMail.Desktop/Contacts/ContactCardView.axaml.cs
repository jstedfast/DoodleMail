// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays a person's avatar and nonempty contact fields in both People and the message reader.
	/// </summary>
	/// <remarks>
	/// Email links notify the host through <see cref="AddressRequested"/>. The card opens website
	/// links in the default browser and reports invalid links or launch failures through <see cref="Notice"/>.
	/// </remarks>
	internal partial class ContactCardView : UserControl
	{
		/// <summary>
		/// Initializes an empty card.
		/// </summary>
		/// <remarks>
		/// The host supplies the contact with <see cref="ShowContact"/> and handles requests to edit it.
		/// </remarks>
		public ContactCardView ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Requests composition to the specific email address chosen on this card.
		/// </summary>
		internal event Action<CachedContact, string>? AddressRequested;

		/// <summary>
		/// Reports a website that could not be opened.
		/// </summary>
		internal event Action<string>? Notice;

		/// <summary>
		/// Presents a contact snapshot without saving it or loading additional contact fields.
		/// </summary>
		/// <param name="person">The cached card to display, or <see langword="null"/> to clear the selection.</param>
		internal void ShowContact (CachedContact? person)
		{
			DataContext = person;
			BirthdayText.Text = FormatBirthday (person?.Birthday ?? "");
			AnniversaryText.Text = FormatBirthday (person?.Anniversary ?? "");
			WorkSection.IsVisible = person is { Company.Length: > 0 } or { JobTitle.Length: > 0 } or { Department.Length: > 0 } or
				{ WorkLocation.Length: > 0 } or { CompanyNamePronunciation.Length: > 0 };
		}

		void OnContactAddress (object? sender, RoutedEventArgs e)
		{
			if (sender is HyperlinkButton { DataContext: ContactField field } && DataContext is CachedContact person &&
				person.Addresses.Contains (field.Value)) {
				e.Handled = true;
				AddressRequested?.Invoke (person, field.Value);
			}
		}

		void OnContactWebsite (object? sender, RoutedEventArgs e)
		{
			if (sender is not HyperlinkButton { DataContext: ContactField field })
				return;

			e.Handled = true;

			var value = field.Value.Trim ();

			if (!Uri.TryCreate (value, UriKind.Absolute, out _) && value.Length > 0 && char.IsLetterOrDigit (value[0]))
				value = "https://" + value;

			if (ReaderLink.Destination (value) is not { } target || target.StartsWith ("mailto:", StringComparison.OrdinalIgnoreCase))
				Notice?.Invoke ("This contact's website is not a valid web address.");
			else if (!DesktopLauncher.Open (target))
				Notice?.Invoke ("Cannot open this website in the default browser.");
		}

		static string FormatBirthday (string birthday)
		{
			bool timed = DateTimeOffset.TryParseExact (birthday, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp);
			var culture = CultureInfo.CurrentCulture;
			var calendar = culture.DateTimeFormat.Calendar;
			DateTime date = default;

			if (timed || DateTime.TryParseExact (birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) {
				if (timed)
					date = timestamp.DateTime;

				if (date < calendar.MinSupportedDateTime || date > calendar.MaxSupportedDateTime)
					return birthday;

				var formatted = date.ToString ("D", culture);
				var weekday = date.ToString ("dddd", culture);

				if (!formatted.Contains (weekday, StringComparison.CurrentCultureIgnoreCase))
					formatted = weekday + ", " + formatted;

				return timed ? formatted + " " + date.ToString ("t", culture) : formatted;
			}

			// A leap year lets February 29 be displayed without inventing a birth year.
			if (calendar is GregorianCalendar && birthday.StartsWith ("--", StringComparison.Ordinal) && DateOnly.TryParseExact ("2000" + birthday[1..],
				"yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
				return dateOnly.ToString ("M", culture);

			return birthday;
		}
	}
}
