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
		/// <value>The subject text or the display text for an unloaded row.</value>
		string Subject { get; }

		/// <summary>
		/// Gets the sender shown in the row's tooltip.
		/// </summary>
		/// <value>The sender's display text, not necessarily a bare mailbox address.</value>
		string Sender { get; }

		/// <summary>
		/// Gets the preview snippet, or null if none is known yet.
		/// </summary>
		/// <value>The available excerpt, or <see langword="null"/> when the row has no preview.</value>
		string? Preview { get; }

		/// <summary>
		/// Gets the receipt time, or null if it is not known.
		/// </summary>
		/// <value>The receipt timestamp with its offset, or <see langword="null"/> if unavailable.</value>
		DateTimeOffset? Received { get; }
	}
}
