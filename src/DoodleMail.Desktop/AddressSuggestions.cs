// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DoodleMail.Storage;
using Google.Apis.Auth;
using VCardKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Holds the exact destination fields shown during copy review and the local or provider snapshot guarding the write.
	/// </summary>
	internal sealed record ReviewedContact (ContactChange Fields, CachedContact? Local, ContactEditSnapshot? Remote);

	/// <summary>
	/// Synchronizes saved contacts for OAuth mail accounts using their mailbox credentials.
	/// </summary>
	internal static class AddressSuggestions
	{
		static readonly AccountBook book = new AccountBook (Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail"));
		static readonly ConcurrentDictionary<Guid, SemaphoreSlim> syncLocks = new ConcurrentDictionary<Guid, SemaphoreSlim> ();
		static readonly SemaphoreSlim refreshRequested = new SemaphoreSlim (0);

		/// <summary>
		/// Wakes the background refresh after an OAuth mailbox has been added or reconnected.
		/// </summary>
		internal static void RequestRefresh ()
		{
			if (refreshRequested.CurrentCount == 0)
				refreshRequested.Release ();
		}

		/// <summary>
		/// Returns whether this account has authorized and cached its contacts.
		/// </summary>
		internal static bool IsEnabled (Guid id)
		{
			return book.ReadContactGrant (id) != null;
		}

		/// <summary>
		/// Searches the local address book and only the selected account's cached contacts; typing never contacts a provider.
		/// </summary>
		internal static IReadOnlyList<ContactAddress> Search (Guid accountId, string query)
		{
			return book.SearchRecipientContacts (accountId, query);
		}

		/// <summary>
		/// Reads a portrait from Local Contacts without contacting any provider.
		/// </summary>
		internal static byte[]? ReadLocalPhoto (SenderPhotoKey key)
		{
			return key.AccountId == Guid.Empty && key.ContactId is { } id ? book.ReadLocalContactPhoto (id) : book.FindLocalContactPhoto (key.Address);
		}

		/// <summary>
		/// Writes the selected contacts in order, loading each portrait only from its owning address book.
		/// </summary>
		/// <remarks>
		/// The caller owns the staging stream and must discard it on cancellation or failure.
		/// Local contacts need no credential; provider exports use the selected account's existing contacts grant.
		/// </remarks>
		internal static async Task ExportContactsAsync (Stream output, MailAccount? account, IReadOnlyList<CachedContact> contacts,
			VCardVersion version, CancellationToken cancellationToken)
		{
			string? token = null;

			foreach (var person in contacts) {
				cancellationToken.ThrowIfCancellationRequested ();
				if (person.AccountId != (account?.Id ?? Guid.Empty))
					throw new InvalidOperationException ("The selected contact belongs to another address book.");

				byte[]? photo;

				if (account == null) {
					photo = book.ReadLocalContactPhoto (person.Id);
				} else {
					RequireGrant (account);
					token ??= await GetContactTokenAsync (account, cancellationToken).ConfigureAwait (false);
					photo = await ProviderPhotoApi.ReadContactPhotoAsync (account.Provider, person.Id, token, cancellationToken).ConfigureAwait (false);
				}

				ComposerMessage.WriteExportCard (output, person, photo, version, cancellationToken);
			}
		}

		/// <summary>
		/// Acquires a contacts access token silently using the selected mailbox's saved credential.
		/// </summary>
		internal static Task<string> GetContactTokenAsync (MailAccount account, CancellationToken cancellationToken)
		{
			return AccountSignIn.GetContactTokenAsync (book, account, cancellationToken);
		}

		static (byte[] Credential, string Cursor) RequireGrant (MailAccount account)
		{
			if (book.ReadContactGrant (account.Id) is not { } grant || !book.List ().Any (saved => saved.Id == account.Id &&
				saved.Provider == account.Provider && saved.Port == account.Port && string.Equals (saved.Host, account.Host, StringComparison.OrdinalIgnoreCase) &&
				string.Equals (saved.Login, account.Login, StringComparison.OrdinalIgnoreCase)))
				throw new InvalidOperationException ("This account or its contacts permission has changed. Reopen People.");

			return grant;
		}

		/// <summary>
		/// Reads a contact for confirmation, binding its provider version to the selected account.
		/// </summary>
		internal static async Task<ContactEditSnapshot> OpenContactAsync (MailAccount account, string token, CachedContact contact,
			CancellationToken cancellationToken)
		{
			if (contact.AccountId != account.Id)
				throw new InvalidOperationException ("This contact belongs to another account.");

			RequireGrant (account);

			var snapshot = await ProviderContactsApi.OpenEditorAsync (account.Provider, token, contact.Id, cancellationToken).ConfigureAwait (false);
			return snapshot with { AccountId = account.Id };
		}

		/// <summary>
		/// Creates one contact and caches only the provider's confirmed response.
		/// </summary>
		internal static Task<ContactChange> CreateContactAsync (MailAccount account, string token, string givenName, string familyName,
			IReadOnlyList<string> addresses, ContactChange details, CancellationToken cancellationToken)
		{
			return WriteContactAsync (account, _ =>
				ProviderContactsApi.CreateContactAsync (account.Provider, token, givenName, familyName, addresses, details, cancellationToken), cancellationToken);
		}

		/// <summary>
		/// Projects the saved fields of a contact without substituting an avatar or a generated display name.
		/// </summary>
		internal static ContactChange EditableDetails (CachedContact person)
		{
			return new ContactChange (person.Id, person.Addresses.Select (address => new ContactAddress (person.Name, address)).ToArray ()) {
				IsDeleted = false, DisplayName = person.DisplayName, GivenName = person.GivenName, FamilyName = person.FamilyName,
				Company = person.Company, JobTitle = person.JobTitle, Department = person.Department,
				WorkLocation = person.WorkLocation, CompanyNamePronunciation = person.CompanyNamePronunciation,
				EmailFields = person.EmailFields, Phones = person.Phones, PostalAddresses = person.PostalAddresses,
				Websites = person.Websites, Birthday = person.Birthday, Anniversary = person.Anniversary,
				SignificantOther = person.SignificantOther, Notes = person.Notes, CreatedAt = person.AddedAt
			};
		}

		/// <summary>
		/// Reads a copy of the selected fields and the owning contact's photo. The destination
		/// assigns its own identity and creation time; a sender or directory image is never copied.
		/// </summary>
		internal static async Task<ContactChange> ReadCopyAsync (AccountBook store, MailAccount? account, string? token,
			CachedContact person, CancellationToken cancellationToken)
		{
			if (person.AccountId != (account?.Id ?? Guid.Empty))
				throw new InvalidOperationException ("The contact belongs to another address book.");

			byte[]? photo;

			if (account == null) {
				photo = await Task.Run (() => store.ReadLocalContactPhoto (person.Id), cancellationToken).ConfigureAwait (false);
			} else {
				ArgumentNullException.ThrowIfNull (token);
				photo = await ReadContactPhotoAsync (account, token, person, cancellationToken).ConfigureAwait (false);
			}

			return EditableDetails (person) with { Id = string.Empty, CreatedAt = null, Photo = photo };
		}

		/// <summary>
		/// Creates a new local or provider identity for a copy or import. The local write includes the photo;
		/// a provider photo must be uploaded separately after the returned identity is confirmed.
		/// </summary>
		internal static async Task<ContactChange> SaveNewContactAsync (AccountBook store, MailAccount? account, string? token, ContactChange details)
		{
			if (account == null) {
				var id = await Task.Run (() => store.SaveLocalContact (details, null)).ConfigureAwait (false);
				return details with { Id = id };
			}

			ArgumentNullException.ThrowIfNull (token);

			var given = details.GivenName.Length == 0 && details.FamilyName.Length == 0 ? details.DisplayName : details.GivenName;

			return await CreateContactAsync (account, token, given, details.FamilyName,
				details.Addresses.Select (a => a.Address).ToArray (), details, CancellationToken.None).ConfigureAwait (false);
		}

		/// <summary>
		/// Refreshes the destination before looking for duplicates, including contacts not in the displayed folder or search.
		/// </summary>
		internal static async Task<ContactDuplicateIndex> ReadCopyIndexAsync (AccountBook store, MailAccount? account, CancellationToken cancellationToken)
		{
			if (account != null) {
				RequireGrant (account);
				await RefreshAsync (account, cancellationToken).ConfigureAwait (false);
			}

			return await Task.Run (() => {
				var index = new ContactDuplicateIndex ();
				var people = account == null ? store.ListLocalContacts () : store.ListContacts (account.Id);

				foreach (var person in people) {
					cancellationToken.ThrowIfCancellationRequested ();

					index.Put (EditableDetails (person));
				}

				return index;
			}, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Reads a versioned destination contact by identity, including its own picture when the incoming contact has one to compare.
		/// </summary>
		internal static async Task<ReviewedContact> ReviewCopyTargetAsync (AccountBook store, MailAccount? account, string? token, string id,
			bool comparePictures, CancellationToken cancellationToken)
		{
			if (account == null) {
				return await Task.Run (() => {
					var person = store.ReadLocalContact (id) ??
						throw new InvalidOperationException ("This destination contact no longer exists.");
					var fields = EditableDetails (person) with { Photo = comparePictures ? store.ReadLocalContactPhoto (id) : null };

					return new ReviewedContact (fields, person, null);
				}, cancellationToken).ConfigureAwait (false);
			}

			ArgumentNullException.ThrowIfNull (token);

			RequireGrant (account);

			var snapshot = await ProviderContactsApi.OpenEditorAsync (account.Provider, token, id, cancellationToken).ConfigureAwait (false);
			byte[]? photo = null;

			if (comparePictures) {
				RequireGrant (account);
				photo = await ProviderPhotoApi.ReadContactPhotoAsync (account.Provider, id, token, cancellationToken).ConfigureAwait (false);
			}

			return new ReviewedContact (snapshot.Details! with { Photo = photo }, null, snapshot with { AccountId = account.Id });
		}

		/// <summary>
		/// Updates only the destination identity reviewed by the user, using its version to reject a stale review.
		/// </summary>
		internal static async Task<ContactChange> SaveReviewedContactAsync (AccountBook store, MailAccount? account, string? token,
			ReviewedContact reviewed, ContactChange details)
		{
			if (account == null && reviewed.Local is { } local && local.Id == details.Id) {
				await Task.Run (() => store.SaveLocalContact (details, local)).ConfigureAwait (false);
				return details;
			}

			if (account == null || token == null || reviewed.Remote is not { } remote || remote.AccountId != account.Id || remote.Id != details.Id)
				throw new InvalidOperationException ("The reviewed contact does not belong to this address book.");

			return await WriteContactAsync (account, _ => ProviderContactsApi.SaveCopyEditAsync (token, remote, details,
				CancellationToken.None), CancellationToken.None).ConfigureAwait (false);
		}

		/// <summary>
		/// Reads a saved contact's own portrait for editing or copying, never a fallback for its email address.
		/// </summary>
		internal static Task<byte[]?> ReadContactPhotoAsync (MailAccount account, string token, CachedContact person, CancellationToken cancellationToken)
		{
			if (person.AccountId != account.Id)
				throw new InvalidOperationException ("The contact belongs to another address book.");

			RequireGrant (account);

			return ProviderPhotoApi.ReadContactPhotoAsync (account.Provider, person.Id, token, cancellationToken);
		}

		/// <summary>
		/// Uploads a portrait to a confirmed contact while its account still has a contact grant.
		/// </summary>
		internal static Task UploadContactPhotoAsync (MailAccount account, string token, string id, byte[] photo, CancellationToken cancellationToken)
		{
			// Check the local grant and prepare any Graph JPEG away from the UI thread.
			return Task.Run (() => {
				RequireGrant (account);
				return ProviderContactsApi.UploadPhotoAsync (account.Provider, token, id, photo, cancellationToken);
			}, cancellationToken);
		}

		/// <summary>
		/// Deletes the contact confirmed in this account and removes its cached addresses only after success.
		/// </summary>
		internal static Task<ContactChange> DeleteContactAsync (MailAccount account, string token, ContactEditSnapshot original,
			CancellationToken cancellationToken)
		{
			if (original.AccountId != account.Id)
				throw new InvalidOperationException ("Reopen this contact in its own account before deleting.");

			return WriteContactAsync (account, check =>
				ProviderContactsApi.DeleteContactAsync (account.Provider, token, original, check, cancellationToken), cancellationToken);
		}

		static async Task<ContactChange> WriteContactAsync (MailAccount account, Func<Action, Task<ContactChange>> write,
			CancellationToken cancellationToken)
		{
			var gate = syncLocks.GetOrAdd (account.Id, static _ => new SemaphoreSlim (1));

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				var grant = RequireGrant (account);
				Action check = () => {
					var current = RequireGrant (account);

					if (grant.Cursor != current.Cursor ||
						!grant.Credential.AsSpan ().SequenceEqual (current.Credential))
						throw new InvalidOperationException ("Contacts access changed. Reopen People before trying again.");
				};

				check ();
				var change = await write (check).ConfigureAwait (false);

				if (!book.ApplyContactSync (account.Id, grant, grant.Credential, new ContactSyncBatch (false, [change], grant.Cursor), default))
					throw new InvalidOperationException ("The provider accepted the change, but the cached address book changed. Sync before retrying.");
				return change;
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Downloads the initial snapshot or refreshes an OAuth mailbox silently, keeping cached contacts on failure.
		/// </summary>
		internal static async Task RefreshAsync (MailAccount account, CancellationToken cancellationToken)
		{
			var gate = syncLocks.GetOrAdd (account.Id, static _ => new SemaphoreSlim (1));

			await gate.WaitAsync (cancellationToken).ConfigureAwait (false);

			try {
				var grant = book.ReadContactGrant (account.Id);
				var token = await GetContactTokenAsync (account, cancellationToken).ConfigureAwait (false);
				var batch = await ProviderContactsApi.FetchAsync (account.Provider, token, grant?.Cursor, cancellationToken).ConfigureAwait (false);

				// Keep only sync state here; the reusable credential belongs to the mailbox.
				if (!book.ApplyContactSync (account.Id, grant, [], batch, cancellationToken))
					throw new InvalidOperationException ("The account changed during contact synchronization.");
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Applies a provider-confirmed edit after any in-flight refresh without advancing the sync cursor or restoring a removed grant.
		/// </summary>
		internal static async Task CacheEditAsync (Guid accountId, ContactChange change)
		{
			var gate = syncLocks.GetOrAdd (accountId, static _ => new SemaphoreSlim (1));

			await gate.WaitAsync ().ConfigureAwait (false);

			try {
				if (book.ReadContactGrant (accountId) is { } grant &&
					!book.ApplyContactSync (accountId, grant, grant.Credential, new ContactSyncBatch (false, [change], grant.Cursor), default) &&
					IsEnabled (accountId))
					throw new InvalidOperationException ("The account changed during synchronization. Reopen People.");
			} finally {
				gate.Release ();
			}
		}

		/// <summary>
		/// Refreshes all OAuth mailboxes at startup and every six hours while the app remains open.
		/// </summary>
		internal static async Task RunAsync (CancellationToken cancellationToken)
		{
			try {
				do {
					try {
						foreach (var account in book.List ()) {
							cancellationToken.ThrowIfCancellationRequested ();

							if (account.Provider is not (MailHost.Gmail or MailHost.Microsoft365))
								continue;

							try {
								await RefreshAsync (account, cancellationToken).ConfigureAwait (false);
							} catch (Exception ex) when (IsSyncError (ex) && !cancellationToken.IsCancellationRequested) {
								Trace.TraceWarning ("Contact refresh failed ({0}); keeping cached suggestions.", ex.GetType ().Name);
							}
						}
					} catch (Exception ex) when (MainWindow.IsConnectionError (ex) && !cancellationToken.IsCancellationRequested) {
						Trace.TraceWarning ("Unable to read address suggestion settings ({0}).", ex.GetType ().Name);
					}

					await refreshRequested.WaitAsync (TimeSpan.FromHours (6), cancellationToken).ConfigureAwait (false);
				} while (!cancellationToken.IsCancellationRequested);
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
