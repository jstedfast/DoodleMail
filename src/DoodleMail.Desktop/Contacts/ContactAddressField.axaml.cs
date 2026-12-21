// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Edits one postal address without attempting to split a provider's formatted-only address into components.
	/// </summary>
	/// <remarks>
	/// A formatted-only address appears in the street box. Changing just the label preserves the
	/// original address text; editing a component rebuilds the text from the nonempty components.
	/// </remarks>
	internal partial class ContactAddressField : UserControl
	{
		readonly ContactField original;
		readonly ContactAddressParts initial;

		/// <summary>
		/// Loads the provider's components and type. Google also accepts a custom type.
		/// </summary>
		/// <remarks>
		/// The field retains the original slot so that hiding the control can signal removal
		/// without shifting other addresses into that slot.
		/// </remarks>
		/// <param name="field">The initial label, formatted address and optional structured components.</param>
		/// <param name="google">Whether to allow free-form labels in addition to Home, Work and Other.</param>
		internal ContactAddressField (ContactField field, bool google)
		{
			InitializeComponent ();

			original = field;
			initial = field.Parts ?? new ContactAddressParts (field.Value, "", "", "", "");
			Kind.ItemsSource = new[] { "Home", "Work", "Other" };
			Kind.IsEditable = google;

			if (google)
				Kind.Text = field.Label;
			else
				Kind.SelectedItem = field.Label;

			Street.Text = initial.Street;
			City.Text = initial.City;
			Region.Text = initial.Region;
			Country.Text = initial.Country;
			PostalCode.Text = initial.PostalCode;

			Kind.PropertyChanged += (_, e) => {
				if (e.Property == (google ? ComboBox.TextProperty : ComboBox.SelectedItemProperty))
					Changed?.Invoke ();
			};

			foreach (var box in new[] { Street, City, Region, Country, PostalCode })
				box.TextChanged += (_, _) => Changed?.Invoke ();
		}

		/// <summary>
		/// Notifies the editor when an address component or its type changes.
		/// </summary>
		internal event Action? Changed;

		/// <summary>
		/// Gets the selected address type, including a custom Google label.
		/// </summary>
		/// <value>The entered or selected type, or an empty string if no type is set.</value>
		internal string Label => (Kind.IsEditable ? Kind.Text : Kind.SelectedItem as string) ?? "";

		/// <summary>
		/// Gets the edited address or an empty slot for a removed address. Untouched components retain the provider's formatting.
		/// </summary>
		/// <returns>The current address, or the original label with an empty value if the control is hidden.</returns>
		internal ContactField ReadAddress ()
		{
			if (!IsVisible)
				return new ContactField (original.Label, "");

			var parts = new ContactAddressParts (Street.Text ?? "", City.Text ?? "", Region.Text ?? "", Country.Text ?? "", PostalCode.Text ?? "");

			if (parts == initial)
				return original with { Label = Label };

			var lines = new[] { parts.Street, parts.City, parts.Region, parts.PostalCode, parts.Country };

			return new ContactField (Label, string.Join ("\n", lines.Where (line => !string.IsNullOrWhiteSpace (line)))) { Parts = parts };
		}
	}
}
