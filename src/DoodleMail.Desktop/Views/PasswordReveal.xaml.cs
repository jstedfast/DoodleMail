// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Security;
using System.Windows.Input;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Adds a reveal toggle to a password box while keeping it as the source for validation and submission.
	/// </summary>
	public partial class PasswordReveal : UserControl
	{
		bool syncing;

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
			get { return Masked.Password; }
			set { Masked.Password = value; }
		}

		/// <summary>
		/// Gets a copy of the password that the caller must dispose after use.
		/// </summary>
		internal SecureString SecurePassword => Masked.SecurePassword;

		/// <summary>
		/// Notifies the host when either editor changes the password.
		/// </summary>
		public event RoutedEventHandler? PasswordChanged;

		/// <summary>
		/// Clears both editors and restores masking.
		/// </summary>
		internal void Clear ()
		{
			Eye.IsChecked = false;
			Masked.Clear ();
		}

		/// <summary>
		/// Directs focus from a label or validation error to the active editor.
		/// </summary>
		protected override void OnGotKeyboardFocus (KeyboardFocusChangedEventArgs e)
		{
			base.OnGotKeyboardFocus (e);
			if (e.NewFocus == this) {
				if (Eye.IsChecked == true)
					Plain.Focus ();
				else
					Masked.Focus ();
			}
		}

		void OnReveal (object sender, RoutedEventArgs e)
		{
			CopyToPlain ();
			AutomationProperties.SetLabeledBy (Plain, AutomationProperties.GetLabeledBy (this));
			Masked.Visibility = Visibility.Collapsed;
			Plain.Visibility = Visibility.Visible;
			Plain.Focus ();
			Plain.CaretIndex = Plain.Text.Length;
		}

		void OnHide (object sender, RoutedEventArgs e)
		{
			Plain.Visibility = Visibility.Collapsed;
			Plain.Clear ();
			Masked.Visibility = Visibility.Visible;
			if (IsVisible && IsKeyboardFocusWithin)
				Masked.Focus ();
		}

		void CopyToPlain ()
		{
			syncing = true;
			try {
				Plain.Text = Masked.Password;
			} finally {
				syncing = false;
			}
		}

		void OnPasswordChanged (object sender, RoutedEventArgs e)
		{
			if (!syncing && Eye.IsChecked == true)
				CopyToPlain ();
			PasswordChanged?.Invoke (this, e);
		}

		void OnPlainChanged (object sender, TextChangedEventArgs e)
		{
			if (syncing || Eye.IsChecked != true)
				return;

			syncing = true;
			try {
				Masked.Password = Plain.Text;
			} finally {
				syncing = false;
			}
		}

		void OnVisibilityChanged (object sender, DependencyPropertyChangedEventArgs e)
		{
			if (!IsVisible)
				Eye.IsChecked = false;
		}
	}
}
