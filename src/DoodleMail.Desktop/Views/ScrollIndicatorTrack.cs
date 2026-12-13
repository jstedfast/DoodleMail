// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Keeps the scroll indicator visible briefly after the offset changes, including wheel and keyboard scrolling.
	/// </summary>
	[PseudoClasses (":scrolling")]
	internal sealed class ScrollIndicatorTrack : Track
	{
		readonly DispatcherTimer idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds (1) };

		/// <summary>
		/// Creates the track with its idle timer stopped.
		/// </summary>
		public ScrollIndicatorTrack ()
		{
			idle.Tick += (_, _) => EndScrolling ();
		}

		/// <summary>
		/// Restarts the idle interval whenever the attached track moves.
		/// </summary>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == ValueProperty && this.IsAttachedToVisualTree ()) {
				PseudoClasses.Set (":scrolling", true);
				idle.Stop ();
				idle.Start ();
			}
		}

		/// <summary>
		/// Stops tracking activity when the scroll view leaves the visual tree.
		/// </summary>
		protected override void OnDetachedFromVisualTree (VisualTreeAttachmentEventArgs e)
		{
			EndScrolling ();
			base.OnDetachedFromVisualTree (e);
		}

		void EndScrolling ()
		{
			idle.Stop ();
			PseudoClasses.Set (":scrolling", false);
		}
	}
}
