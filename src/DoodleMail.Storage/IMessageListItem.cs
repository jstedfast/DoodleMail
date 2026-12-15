// SPDX-License-Identifier: GPL-3.0-only

namespace DoodleMail.Storage {
	/// <summary>
	/// Provides the text a message list row displays, including rows that are not loaded yet.
	/// </summary>
	/// <remarks>
	/// The message list's templates bind to this interface, so their bindings are compiled rather than resolved by reflection.
	/// </remarks>
	public interface IMessageListItem
	{
		/// <summary>
		/// Gets the subject shown in the row.
		/// </summary>
		string Subject { get; }

		/// <summary>
		/// Gets the sender shown in the row's tooltip.
		/// </summary>
		string Sender { get; }

		/// <summary>
		/// Gets the preview snippet, or null if none is known yet.
		/// </summary>
		string? Preview { get; }

		/// <summary>
		/// Gets the receipt time, or null if it is not known.
		/// </summary>
		DateTimeOffset? Received { get; }
	}
}
