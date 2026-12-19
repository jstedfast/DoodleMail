// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The photo layer of a sender avatar, filled in asynchronously from local contacts or a permitted online source.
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
		/// Gets or sets the <see cref="SenderPhotoKey"/> to look up, or an empty value when the sender has no address.
		/// </summary>
		public object? Address {
			get => GetValue (AddressProperty);
			set => SetValue (AddressProperty, value);
		}

		/// <summary>
		/// Gets the sender to look up, when <see cref="Address"/> holds one.
		/// </summary>
		internal SenderPhotoKey? Key => Address as SenderPhotoKey;

		/// <summary>
		/// Checks whether this avatar still needs the requested sender. A hidden pane defers the lookup until shown.
		/// </summary>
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
		protected override void OnAttachedToVisualTree (VisualTreeAttachmentEventArgs e)
		{
			base.OnAttachedToVisualTree (e);
			App.Current.AttachPhoto (this);
		}

		/// <summary>
		/// Stops receiving photo refreshes after the avatar leaves the visual tree.
		/// </summary>
		protected override void OnDetachedFromVisualTree (VisualTreeAttachmentEventArgs e)
		{
			StopWatchingAncestor ();
			base.OnDetachedFromVisualTree (e);
			App.Current.DetachPhoto (this);
		}

		/// <summary>
		/// Starts a new lookup when the sender changes or the avatar becomes visible.
		/// </summary>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if ((change.Property == AddressProperty || change.Property == IsVisibleProperty) && VisualRoot != null)
				App.Current.RefreshPhoto (this);
		}
	}
}
