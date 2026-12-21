// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prepares dynamic toolbar choices in the menu that will display them, whether
	/// opened from the toolbar button or nested under More.
	/// </summary>
	internal sealed class ToolbarMenu : ContextMenu
	{
		/// <summary>
		/// Creates a menu that stays closed when no choices are available.
		/// </summary>
		public ToolbarMenu ()
		{
			Opened += (_, _) => {
				Prepare (this);

				if (ItemCount == 0)
					Close ();
			};
		}

		/// <summary>
		/// Uses the standard context menu theme when opened directly.
		/// </summary>
		protected override Type StyleKeyOverride {
			get { return typeof (ContextMenu); }
		}

		/// <summary>
		/// Updates the supplied host's commands and check marks for the current selection.
		/// </summary>
		public event EventHandler<ItemsControl>? Preparing;

		/// <summary>
		/// Requests the current choices from the owner of the toolbar action.
		/// </summary>
		/// <param name="host">The context menu or the submenu in More.</param>
		internal void Prepare (ItemsControl host)
		{
			Preparing?.Invoke (this, host);
		}
	}
}
