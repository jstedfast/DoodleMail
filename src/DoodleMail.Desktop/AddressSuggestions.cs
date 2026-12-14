// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DoodleMail.Storage;
using Google.Apis.Auth;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Maintains opt-in local address suggestions independently of mail and sender-photo credentials.
	/// </summary>
	internal static class AddressSuggestions
	{
		static readonly AccountBook book = new AccountBook (Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));

		/// <summary>
		/// Returns whether this account has authorized and cached its contacts.
		/// </summary>
		internal static bool IsEnabled (Guid id)
		{
			return book.ReadContactGrant (id) != null;
		}

		/// <summary>
		/// Searches only the selected account's local snapshot; typing never contacts the provider.
		/// </summary>
		internal static IReadOnlyList<ContactAddress> Search (Guid accountId, string query)
		{
			return book.SearchContacts (accountId, query);
		}

		/// <summary>
		/// Requests interactive consent and saves the grant only after the first complete download.
		/// </summary>
		internal static Task EnableAsync (MailAccount account, CancellationToken cancellationToken)
		{
			return SyncAsync (account, null, cancellationToken);
		}

		/// <summary>
		/// Removes the grant and cached addresses without changing mail sign-in or photo consent.
		/// </summary>
		internal static void Disable (Guid id)
		{
			book.ClearContacts (id);
		}

		/// <summary>
		/// Refreshes an opted-in account silently, leaving its previous snapshot available on failure.
		/// </summary>
		internal static async Task RefreshAsync (MailAccount account, CancellationToken cancellationToken)
		{
			if (book.ReadContactGrant (account.Id) is { } grant)
				await SyncAsync (account, grant, cancellationToken).ConfigureAwait (false);
		}

		static async Task SyncAsync (MailAccount account, (byte[] Credential, string Cursor)? grant, CancellationToken cancellationToken)
		{
			var access = await AccountSignIn.PhotoAccessAsync (account, false, grant?.Credential, cancellationToken).ConfigureAwait (false);
			var batch = await ProviderContactsApi.FetchAsync (account.Provider, access.Token, grant?.Cursor, cancellationToken).ConfigureAwait (false);

			if (!book.ApplyContactSync (account.Id, grant, access.Credential, batch, cancellationToken) && grant == null)
				throw new InvalidOperationException ("The account or its contact permissions changed during synchronization.");
		}

		/// <summary>
		/// Refreshes saved grants at startup and every six hours while the app remains open.
		/// </summary>
		internal static async Task RunAsync (CancellationToken cancellationToken)
		{
			using var timer = new PeriodicTimer (TimeSpan.FromHours (6));

			try {
				do {
					try {
						foreach (var account in book.List ()) {
							cancellationToken.ThrowIfCancellationRequested ();

							try {
								await RefreshAsync (account, cancellationToken).ConfigureAwait (false);
							} catch (Exception ex) when (IsSyncError (ex) && !cancellationToken.IsCancellationRequested) {
								Trace.TraceWarning ("Contact refresh failed ({0}); keeping cached suggestions.", ex.GetType ().Name);
							}
						}
					} catch (Exception ex) when (MainWindow.IsConnectionError (ex) && !cancellationToken.IsCancellationRequested) {
						Trace.TraceWarning ("Unable to read address suggestion settings ({0}).", ex.GetType ().Name);
					}
				} while (await timer.WaitForNextTickAsync (cancellationToken).ConfigureAwait (false));
			} catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
				// Normal application shutdown.
			}
		}

		/// <summary>
		/// Identifies provider, authentication and local cache errors that can be reported without discarding contacts.
		/// </summary>
		internal static bool IsSyncError (Exception ex)
		{
			return MainWindow.IsConnectionError (ex) || ex is JsonException or InvalidJwtException or COMException or ArgumentException;
		}
	}
}
