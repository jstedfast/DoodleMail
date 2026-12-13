// SPDX-License-Identifier: GPL-3.0-only

using System.Security;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Adds a reveal toggle to a password box while keeping it as the source for validation and submission.
	/// </summary>
	/// <remarks>
	/// One Avalonia text box holds the password; the toggle switches its <see cref="TextBox.RevealPassword"/> state, so
	/// there is never a second plain-text copy to keep in sync. Hiding the control, or calling <see cref="Clear"/>, masks
	/// the password again.
	/// </remarks>
	public partial class PasswordReveal : UserControl
	{
		/// <summary>
		/// Creates the initially masked password editor.
		/// </summary>
		public PasswordReveal ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Gets or sets the password used by the dialog, regardless of reveal state.
		/// </summary>
		internal string Password {
			get { return Field.Text ?? ""; }
			set { Field.Text = value; }
		}

		/// <summary>
		/// Gets a copy of the password that the caller must dispose after use.
		/// </summary>
		internal SecureString SecurePassword {
			get {
				var secure = new SecureString ();

				foreach (var c in Password)
					secure.AppendChar (c);
				secure.MakeReadOnly ();
				return secure;
			}
		}

		/// <summary>
		/// Notifies the host when the password changes.
		/// </summary>
		public event EventHandler<RoutedEventArgs>? PasswordChanged;

		/// <summary>
		/// Clears the password and restores masking.
		/// </summary>
		internal void Clear ()
		{
			Eye.IsChecked = false;
			Field.Clear ();
		}

		/// <summary>
		/// Directs focus from a label or validation error to the editor.
		/// </summary>
		protected override void OnGotFocus (FocusChangedEventArgs e)
		{
			base.OnGotFocus (e);
			if (e.Source == this)
				Field.Focus ();
		}

		/// <summary>
		/// Masks the password again whenever the control is hidden.
		/// </summary>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);
			if (change.Property == IsVisibleProperty && !IsVisible)
				Eye.IsChecked = false;
		}

		void OnEyeChanged (object? sender, RoutedEventArgs e)
		{
			AutomationProperties.SetLabeledBy (Field, AutomationProperties.GetLabeledBy (this));
			if (Eye.IsChecked == true) {
				Field.Focus ();
				Field.CaretIndex = Field.Text?.Length ?? 0;
			}
		}

		void OnTextChanged (object? sender, TextChangedEventArgs e)
		{
			PasswordChanged?.Invoke (this, e);
		}
	}
}
