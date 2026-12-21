// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reads the process-level switch for developer features.
	/// </summary>
	/// <remarks>
	/// Only the literal value <c>1</c> in <c>DOODLEMAIL_DEVELOPER</c> enables the mode; it is not a saved account preference.
	/// </remarks>
	internal static class DeveloperMode
	{
		/// <summary>
		/// Gets whether developer features are enabled for this process.
		/// </summary>
		/// <remarks>
		/// The environment is read on access; the switch is not written to the user's mail settings.
		/// </remarks>
		/// <value>True only when <c>DOODLEMAIL_DEVELOPER</c> equals <c>1</c>.</value>
		internal static bool IsEnabled {
			get {
				return Environment.GetEnvironmentVariable ("DOODLEMAIL_DEVELOPER") == "1";
			}
		}
	}
}
