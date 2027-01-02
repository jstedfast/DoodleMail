// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace DoodleMail.Desktop
{
	/// <summary>
	/// Identifies an archive or replica mailbox without persisting a profile or credentials.
	/// </summary>
	internal sealed record TransferLocation (Guid? Account, string Key, string Name, uint Validity);

	/// <summary>
	/// Describes the last durable boundary of a serialized transfer. A destination UID
	/// alone is a receipt, not proof of a live copy or permission to remove a source.
	/// </summary>
	internal sealed record TransferReceipt (TransferLocation Source, uint Uid, TransferLocation Destination, bool Move,
		int Completed, int Total, uint? Delivered = null, bool Removing = false, bool Finished = false);

	[JsonSerializable (typeof (TransferReceipt))]
	internal sealed partial class TransferJson : JsonSerializerContext
	{
	}

	/// <summary>
	/// Records the one cross-store transfer allowed on the folder queue.
	/// </summary>
	/// <remarks>
	/// Each checkpoint commits independently before the next mutation. Exclusive locking
	/// prevents another window or process from acknowledging live work. After interruption
	/// the record is for explicit review only, never an instruction to replay APPEND or STORE.
	/// </remarks>
	internal sealed class TransferJournal : IDisposable
	{
		readonly SqliteConnection db;
		readonly bool interrupted;

		/// <summary>
		/// Opens the independent progress database, retaining any interrupted operation.
		/// </summary>
		internal TransferJournal (string path)
		{
			db = new SqliteConnection (new SqliteConnectionStringBuilder {
				DataSource = path, Pooling = false, DefaultTimeout = 1
			}.ToString ());

			try {
				db.Open ();
				using var cmd = db.CreateCommand ();

				cmd.CommandText = """
					PRAGMA locking_mode=EXCLUSIVE;
					PRAGMA synchronous=FULL;
					CREATE TABLE IF NOT EXISTS progress (id INTEGER PRIMARY KEY CHECK (id=1), receipt TEXT NOT NULL);
					""";
				cmd.ExecuteNonQuery ();
				cmd.CommandText = "SELECT receipt FROM progress WHERE id=1";

				if (cmd.ExecuteScalar () is string json) {
					Current = JsonSerializer.Deserialize (json, TransferJson.Default.TransferReceipt) ??
						throw new InvalidOperationException (Localization.Shell.TransferReviewRequired);
					interrupted = true;
				}
			} catch (JsonException ex) {
				db.Dispose ();
				throw new InvalidOperationException (Localization.Shell.TransferReviewRequired, ex);
			} catch {
				db.Dispose ();
				throw;
			}
		}

		/// <summary>
		/// Gets the last committed checkpoint or null when no review is outstanding.
		/// </summary>
		internal TransferReceipt? Current { get; private set; }

		/// <summary>
		/// Claims one selected membership before dispatch. Never overwrites an interrupted request.
		/// </summary>
		internal void Begin (TransferReceipt receipt)
		{
			if (interrupted || Current is { Finished: false })
				throw new InvalidOperationException (Localization.Shell.TransferReviewRequired);

			Save (receipt);
		}

		/// <summary>
		/// Saves the assigned UID before verification, then the verified copy before removal.
		/// </summary>
		internal void RecordCopy (uint uid, bool removing)
		{
			if (interrupted || Current is not { Finished: false } receipt)
				throw new InvalidOperationException (Localization.Shell.TransferReviewRequired);

			Save (receipt with { Delivered = uid, Removing = removing });
		}

		/// <summary>
		/// Advances the confirmed prefix after verification, releasing the last claim on success.
		/// </summary>
		internal void Complete ()
		{
			if (interrupted || Current is not { Finished: false, Delivered: not null } receipt || receipt.Move != receipt.Removing)
				throw new InvalidOperationException (Localization.Shell.TransferReviewRequired);

			int completed = receipt.Completed + 1;

			Save (completed == receipt.Total ? null : receipt with { Finished = true, Completed = completed });
		}

		/// <summary>
		/// Clears a reviewed checkpoint without touching any mailbox.
		/// </summary>
		internal void Acknowledge ()
		{
			if (interrupted)
				Save (null);
		}

		void Save (TransferReceipt? receipt)
		{
			using var cmd = db.CreateCommand ();

			if (receipt == null) {
				cmd.CommandText = "DELETE FROM progress WHERE id=1";
			} else {
				cmd.CommandText = "INSERT OR REPLACE INTO progress (id,receipt) VALUES (1,$receipt)";
				cmd.Parameters.AddWithValue ("$receipt", JsonSerializer.Serialize (receipt, TransferJson.Default.TransferReceipt));
			}

			cmd.ExecuteNonQuery ();
			Current = receipt;
		}

		/// <summary>
		/// Releases the exclusive lock without discarding the checkpoint.
		/// </summary>
		public void Dispose ()
		{
			db.Dispose ();
		}
	}
}
