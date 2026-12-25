// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays a contact photo or a sender image from a permitted online source.
	/// </summary>
	/// <remarks>
	/// The control registers with the application while it is in the visual tree, so that changing photo permissions
	/// refreshes every visible avatar. Recycled list rows change <see cref="Address"/>, which starts a new lookup and
	/// discards a late result for the previous sender. The tool tip reports where the photo came from or why there is none.
	/// </remarks>
	public sealed class SenderPhoto : Image
	{
		Visual? hiddenAncestor;

		/// <summary>
		/// Identifies the <see cref="Address"/> property.
		/// </summary>
		public static readonly StyledProperty<object?> AddressProperty =
			AvaloniaProperty.Register<SenderPhoto, object?> (nameof (Address));

		/// <summary>
		/// Gets or sets the <see cref="SenderPhotoKey"/> to look up, a cache-only <see cref="DomainBadge"/>,
		/// or an empty value when the sender has no address.
		/// </summary>
		/// <value>The avatar binding result. Missing images leave the initials visible.</value>
		public object? Address {
			get => GetValue (AddressProperty);
			set => SetValue (AddressProperty, value);
		}

		/// <summary>
		/// Gets the sender to look up, when <see cref="Address"/> holds one.
		/// </summary>
		/// <value>The current photo key, or null while the binding has no usable identity.</value>
		internal SenderPhotoKey? Key => Address as SenderPhotoKey;

		/// <summary>
		/// Distinguishes lookups for the same row before and after a message body becomes available.
		/// </summary>
		/// <value>The most recent request number for this control.</value>
		internal int LookupVersion { get; set; }

		/// <summary>
		/// Checks whether this avatar still needs the requested sender.
		/// </summary>
		/// <remarks>
		/// A recycled row may now represent another sender. If only an ancestor is hidden, the avatar
		/// watches for that ancestor to become visible before requesting a refresh.
		/// </remarks>
		/// <param name="sender">The identity captured for the pending lookup.</param>
		/// <returns>True only while the avatar is attached, effectively visible and still bound to that identity.</returns>
		internal bool CanLoad (SenderPhotoKey sender)
		{
			if (VisualRoot == null || !Equals (Key, sender))
				return false;

			if (IsEffectivelyVisible)
				return true;

			if (IsVisible && hiddenAncestor == null) {
				hiddenAncestor = this.GetVisualAncestors ().FirstOrDefault (ancestor => !ancestor.IsVisible);

				if (hiddenAncestor != null)
					hiddenAncestor.PropertyChanged += OnAncestorChanged;
			}

			return false;
		}

		void OnAncestorChanged (object? sender, AvaloniaPropertyChangedEventArgs e)
		{
			if (e.Property != IsVisibleProperty || hiddenAncestor?.IsVisible != true)
				return;

			StopWatchingAncestor ();
			App.Current.RefreshPhoto (this);
		}

		void StopWatchingAncestor ()
		{
			if (hiddenAncestor != null) {
				hiddenAncestor.PropertyChanged -= OnAncestorChanged;
				hiddenAncestor = null;
			}
		}

		/// <summary>
		/// Registers with the application's photo cache and starts the lookup.
		/// </summary>
		/// <param name="e">The attachment to the new visual root.</param>
		protected override void OnAttachedToVisualTree (VisualTreeAttachmentEventArgs e)
		{
			base.OnAttachedToVisualTree (e);
			App.Current.AttachPhoto (this);
		}

		/// <summary>
		/// Stops receiving photo refreshes after the avatar leaves the visual tree.
		/// </summary>
		/// <param name="e">The visual tree attachment that has ended.</param>
		protected override void OnDetachedFromVisualTree (VisualTreeAttachmentEventArgs e)
		{
			StopWatchingAncestor ();
			base.OnDetachedFromVisualTree (e);
			App.Current.DetachPhoto (this);
		}

		/// <summary>
		/// Requests a photo refresh when the sender or visibility changes on an attached avatar.
		/// </summary>
		/// <param name="change">The change to inspect for an address or visibility update.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if ((change.Property == AddressProperty || change.Property == IsVisibleProperty) && VisualRoot != null)
				App.Current.RefreshPhoto (this);
		}
	}
}
