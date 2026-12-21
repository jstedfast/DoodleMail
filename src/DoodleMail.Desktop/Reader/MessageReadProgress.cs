// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using MailKit;
using MimeKit.IO;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Publishes progress snapshots for downloading, parsing, and preparing one message.
	/// </summary>
	/// <remarks>
	/// MailKit reports transferred bytes even when the total is unknown. A missing total yields an indeterminate progress indicator.
	/// </remarks>
	internal sealed class MessageReadProgress : ITransferProgress
	{
		/// <summary>
		/// Captures the current progress label and optional percentage together.
		/// </summary>
		/// <remarks>
		/// Publishing the label and percentage together keeps the UI from displaying one stage's label with another stage's progress.
		/// </remarks>
		/// <param name="Label">The stage displayed in the reader.</param>
		/// <param name="Percent">Percentage for a measured stage, or null when indeterminate.</param>
		internal sealed record State (string Label, int? Percent);
		volatile State state = new State ("Opening message", null);
		/// <summary>
		/// Gets the latest published progress snapshot.
		/// </summary>
		/// <remarks>
		/// Read once per display update to keep the label paired with its corresponding percentage.
		/// </remarks>
		/// <value>The stage label and its optional percentage.</value>
		internal State Current { get { return state; } }

		/// <summary>
		/// Publishes a stage label and percentage together.
		/// </summary>
		/// <remarks>
		/// Unchanged updates retain the current snapshot, avoiding allocations when frequent reads report the same percentage.
		/// </remarks>
		/// <param name="label">Stage to show in the reader.</param>
		/// <param name="percent">Measured percentage, or null for indeterminate progress.</param>
		internal void Update (string label, int? percent = null)
		{
			var previous = state;
			if (previous.Label != label || previous.Percent != percent)
				state = new State (label, percent);
		}

		/// <summary>
		/// Converts measured progress to an integer percentage for an unfinished operation.
		/// </summary>
		/// <remarks>
		/// The display stays below 100 even after all bytes are read because message preparation can continue afterward.
		/// </remarks>
		/// <param name="value">Amount processed so far.</param>
		/// <param name="total">Known positive total in the same units.</param>
		/// <returns>A percentage from zero through 99.</returns>
		internal static int Percent (long value, long total)
		{
			return (int) Math.Clamp (100d * value / total, 0, 99);
		}

		/// <summary>
		/// Reports a download whose final size is unknown.
		/// </summary>
		/// <remarks>
		/// Shows download activity without a percentage because MailKit did not supply a total.
		/// </remarks>
		/// <param name="bytesTransferred">Cumulative byte count reported by MailKit.</param>
		public void Report (long bytesTransferred)
		{
			Update ("Downloading message");
		}

		/// <summary>
		/// Reports download progress relative to the advertised message size.
		/// </summary>
		/// <remarks>
		/// Caps measured progress at 99 percent since the reader must still prepare the message.
		/// </remarks>
		/// <param name="bytesTransferred">Cumulative byte count reported by MailKit.</param>
		/// <param name="totalSize">Expected transfer size in bytes; a nonpositive value produces indeterminate progress.</param>
		public void Report (long bytesTransferred, long totalSize)
		{
			Update ("Downloading message", totalSize > 0 ? Percent (bytesTransferred, totalSize) : null);
		}

		/// <summary>
		/// Reports MIME parser progress while reading a bounded region of the cached message.
		/// </summary>
		/// <remarks>
		/// MimeKit may read a source-backed part again after parsing. Only reads in the parsing phase count toward the parser progress display.
		/// </remarks>
		internal sealed class ParseStream : BoundedStream
		{
			readonly MessageReadProgress progress;

			/// <summary>
			/// Measures reads from the beginning of a seekable message stream.
			/// </summary>
			/// <remarks>
			/// Progress is based on position within the bounded message, not cumulative bytes read across later seeks.
			/// Disposing this wrapper leaves the underlying stream open for its owner.
			/// </remarks>
			/// <param name="source">The underlying cached MIME source.</param>
			/// <param name="length">End boundary in bytes, measured from the beginning of the source.</param>
			/// <param name="progress">Receiver for parser position updates.</param>
			/// <exception cref="ArgumentNullException">
			/// The underlying message stream is null.
			/// </exception>
			public ParseStream (Stream source, long length, MessageReadProgress progress) : base (source, 0, length, true)
			{
				this.progress = progress;
			}

			/// <summary>
			/// Gets or sets whether reads report parser progress.
			/// </summary>
			/// <remarks>
			/// Disable after MIME parsing so later reads of source-backed parts do not reset the displayed stage.
			/// </remarks>
			/// <value>True initially; false to read without parser updates.</value>
			internal bool Parsing { get; set; } = true;

			/// <summary>
			/// Reads bytes within the cached message boundary and reports parser progress.
			/// </summary>
			/// <remarks>
			/// Only reads during parsing update progress; later source-backed MIME part reads do not.
			/// </remarks>
			/// <param name="buffer">Destination for bytes read from the cached message.</param>
			/// <param name="offset">Zero-based starting index in the destination buffer.</param>
			/// <param name="count">Maximum number of bytes to read.</param>
			/// <returns>The number of bytes copied, or zero for an empty request or at end of stream.</returns>
			/// <exception cref="ArgumentNullException">
			/// The destination buffer is null.
			/// </exception>
			/// <exception cref="ArgumentOutOfRangeException">
			/// The offset or count is negative or the requested range does not fit in the buffer.
			/// </exception>
			/// <exception cref="ObjectDisposedException">
			/// The stream has been disposed.
			/// </exception>
			/// <exception cref="NotSupportedException">
			/// The underlying stream does not support reading.
			/// </exception>
			/// <exception cref="IOException">
			/// An I/O failure occurred while reading the source.
			/// </exception>
			public override int Read (byte[] buffer, int offset, int count)
			{
				int read = base.Read (buffer, offset, count);

				if (Parsing && EndBoundary > 0)
					progress.Update ("Parsing cached message", Percent (Position, EndBoundary));

				return read;
			}
		}
	}
}
