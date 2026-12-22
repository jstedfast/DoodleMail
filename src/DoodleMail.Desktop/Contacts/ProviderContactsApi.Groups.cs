// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	internal static partial class ProviderContactsApi
	{
		const string GoogleGroups = "https://people.googleapis.com/v1/contactGroups";
		const string GraphLists = Graph + "distributionLists";
		const string GraphCategories = Graph + "outlook/masterCategories";

		/// <summary>
		/// Reads the category names assigned to an Outlook contact.
		/// </summary>
		/// <remarks>
		/// Outlook stores names on the card, not identifiers from the master category list.
		/// </remarks>
		/// <param name="contact">The Graph contact object.</param>
		/// <returns>The assigned names, or an empty array if the categories array is absent.</returns>
		/// <exception cref="InvalidDataException">
		/// A category name is <see langword="null"/>.
		/// </exception>
		static string[] GraphCategoryNames (JsonElement contact)
		{
			return contact.TryGetProperty ("categories", out var names) && names.ValueKind == JsonValueKind.Array ?
				names.EnumerateArray ().Select (name => name.GetString () ?? throw new InvalidDataException ("Invalid contact category.")).ToArray () : [];
		}

		/// <summary>
		/// Builds the People API URL for a Google label.
		/// </summary>
		/// <remarks>
		/// Only a contact group resource name with a single valid identifier is accepted.
		/// </remarks>
		/// <param name="id">The resource name returned by Google.</param>
		/// <returns>The URL of the label.</returns>
		/// <exception cref="InvalidDataException">
		/// The resource name is invalid.
		/// </exception>
		static string GoogleGroupUrl (string id)
		{
			const string prefix = "contactGroups/";

			if (!id.StartsWith (prefix, StringComparison.Ordinal) || id.Length == prefix.Length ||
				!id[prefix.Length..].All (character => char.IsAsciiLetterOrDigit (character) || character is '-' or '_'))
				throw new InvalidDataException ("Invalid Google contact group identifier.");

			return GoogleGroups + "/" + id[prefix.Length..];
		}

		/// <summary>
		/// Builds the Microsoft Graph URL for a list or master category.
		/// </summary>
		/// <remarks>
		/// The group kind selects the endpoint. The validated resource ID is escaped as a single path segment.
		/// </remarks>
		/// <param name="group">The provider group to address.</param>
		/// <returns>The URL of the Outlook resource.</returns>
		/// <exception cref="InvalidDataException">
		/// The resource ID is invalid.
		/// </exception>
		static string GraphGroupUrl (ContactGroup group)
		{
			if (!IsFolderId (group.Id))
				throw new InvalidDataException ("Invalid Microsoft contact group identifier.");

			return (group.IsCategory ? GraphCategories : GraphLists) + "/" + Uri.EscapeDataString (group.Id);
		}

		/// <summary>
		/// Reads a user-created Google label and its version.
		/// </summary>
		/// <remarks>
		/// The label resource supplies the definition. Memberships come from the contact records.
		/// </remarks>
		/// <param name="accountId">The ID of the mailbox that owns the group.</param>
		/// <param name="item">The contact group returned by the People API.</param>
		/// <returns>The label with its resource name and entity tag.</returns>
		static ContactGroup GoogleList (Guid accountId, JsonElement item)
		{
			var id = Required (item, "resourceName");

			GoogleGroupUrl (id);

			return new ContactGroup (accountId, id, Required (item, "name"), false) { Version = Required (item, "etag") };
		}

		/// <summary>
		/// Reads an Outlook master category or an expanded distribution list.
		/// </summary>
		/// <remarks>
		/// Category assignments arrive on contacts. List members retain both the contact ID, when known, and
		/// the original routing identifiers needed for subsequent edits.
		/// </remarks>
		/// <param name="accountId">The ID of the mailbox that owns the group.</param>
		/// <param name="item">The Graph resource to read.</param>
		/// <param name="category">True for a master category; false for a distribution list.</param>
		/// <returns>The category definition or the list with all its recipients.</returns>
		/// <exception cref="InvalidDataException">
		/// The list omits members or contains an incomplete member collection.
		/// </exception>
		static ContactGroup GraphGroup (Guid accountId, JsonElement item, bool category)
		{
			var group = new ContactGroup (accountId, Required (item, "id"), Required (item, "displayName"), category,
				category ? Text (item, "color") ?? "none" : "none");

			GraphGroupUrl (group);

			if (category)
				return group;

			if (!item.TryGetProperty ("members", out var members) || item.TryGetProperty ("members@odata.nextLink", out _))
				throw new InvalidDataException ("Microsoft did not return the complete contact list.");

			var recipients = new List<ContactGroupMember> ();

			foreach (var member in members.EnumerateArray ()) {
				var type = Required (member, "type");
				var memberId = SortText (member, "memberId");
				var key = Required (member, "id");
				var contactId = type == "contact" ? memberId : string.Empty;

				if (type == "contact" && member.TryGetProperty ("contact", out var contact) && contact.ValueKind == JsonValueKind.Object)
					contactId = Required (contact, "id");

				recipients.Add (new ContactGroupMember (contactId, key, SortText (member, "displayName"), type, memberId));
			}

			return group with { Version = Required (item, "changeKey"), Members = recipients };
		}

		/// <summary>
		/// Downloads Google labels, Outlook distribution lists or Outlook master categories.
		/// </summary>
		/// <remarks>
		/// Outlook lists include their recipients. Google memberships and Outlook category assignments arrive
		/// with the contact delta. The cache derives read-only Family, Friends and Coworkers lists from those
		/// memberships rather than importing Google system groups.
		/// </remarks>
		/// <param name="accountId">The ID of the mailbox that owns the group.</param>
		/// <param name="provider">The service that owns the address book.</param>
		/// <param name="token">The access token for the selected mailbox.</param>
		/// <param name="categories">True to request Outlook master categories instead of lists.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <param name="transport">The caller-owned HTTP client, or <see langword="null"/> to use the shared client.</param>
		/// <returns>A task whose result is the complete snapshot of the requested group kind.</returns>
		/// <exception cref="NotSupportedException">
		/// The provider does not synchronize the requested group kind.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The response contains an invalid continuation, exceeds the page limit or omits required group data.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// A group page or a required membership request failed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The group read was canceled or a request timed out.
		/// </exception>
		internal static async Task<IReadOnlyList<ContactGroup>> FetchGroupsAsync (Guid accountId, MailHost provider, string token,
			bool categories, CancellationToken cancellationToken, HttpClient? transport = null)
		{
			var http = transport ?? client;
			var google = provider == MailHost.Gmail;
			var endpoint = (provider, categories) switch {
				(MailHost.Gmail, false) => GoogleGroups,
				(MailHost.Microsoft365, false) => GraphLists,
				(MailHost.Microsoft365, true) => GraphCategories,
				_ => throw new NotSupportedException ("This address book does not synchronize these groups.")
			};
			var url = google ? endpoint + "?pageSize=1000" : endpoint;
			var seen = new HashSet<string> (StringComparer.Ordinal);
			var groups = new List<ContactGroup> ();

			for (int page = 0; page < MaxPages && seen.Add (url); page++) {
				using var data = await ReadPageAsync (http, url, token, cancellationToken).ConfigureAwait (false);
				var root = data.RootElement;

				if (google) {
					if (root.TryGetProperty ("contactGroups", out var items)) {
						foreach (var item in items.EnumerateArray ()) {
							if (Required (item, "groupType") == "USER_CONTACT_GROUP")
								groups.Add (GoogleList (accountId, item));
						}
					}
				} else {
					foreach (var item in root.GetProperty ("value").EnumerateArray ()) {
						if (categories || item.TryGetProperty ("members", out _)) {
							groups.Add (GraphGroup (accountId, item, categories));
						} else {
							var list = new ContactGroup (accountId, Required (item, "id"), Required (item, "displayName"), false);

							groups.Add (await ReadGraphListAsync (http, token, list, cancellationToken).ConfigureAwait (false));
						}
					}
				}

				var next = Text (root, google ? "nextPageToken" : "@odata.nextLink");

				if (string.IsNullOrEmpty (next))
					return groups;

				if (!google && !next.StartsWith (endpoint + "?", StringComparison.Ordinal))
					throw new InvalidDataException ("Invalid Microsoft contact group continuation.");

				url = google ? endpoint + "?pageSize=1000&pageToken=" + Uri.EscapeDataString (next) : next;
			}

			throw new InvalidDataException ("Repeated or excessive contact group pagination.");
		}

		/// <summary>
		/// Reads an Outlook distribution list with its members expanded.
		/// </summary>
		/// <remarks>
		/// The response must describe the requested list and include its complete membership.
		/// </remarks>
		/// <param name="http">The HTTP client borrowed for these requests.</param>
		/// <param name="token">The access token for the selected mailbox.</param>
		/// <param name="group">The list whose resource ID identifies the request.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <returns>The current list with its change key and routing details.</returns>
		/// <exception cref="InvalidDataException">
		/// The list identity differs or the membership is incomplete.
		/// </exception>
		static async Task<ContactGroup> ReadGraphListAsync (HttpClient http, string token, ContactGroup group, CancellationToken cancellationToken)
		{
			using var data = await ReadPageAsync (http, GraphGroupUrl (group) + "?$expand=members", token, cancellationToken).ConfigureAwait (false);
			var saved = GraphGroup (group.AccountId, data.RootElement, false);

			return saved.Id == group.Id ? saved : throw new InvalidDataException ("Unexpected Microsoft contact list.");
		}

		/// <summary>
		/// Sends a single provider request to change a group or its memberships.
		/// </summary>
		/// <remarks>
		/// A supplied entity tag is sent as an If-Match precondition. The response is bounded and copied
		/// before disposal. Cancellation does not establish whether the provider applied the change.
		/// </remarks>
		/// <param name="http">The HTTP client borrowed for these requests.</param>
		/// <param name="token">The access token for the selected mailbox.</param>
		/// <param name="method">The HTTP method for the operation.</param>
		/// <param name="url">The provider endpoint for this change.</param>
		/// <param name="body">The JSON payload, or <see langword="null"/> for a request without a body.</param>
		/// <param name="version">The reviewed entity tag, or <see langword="null"/> to omit the precondition.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <returns>The response object, or an undefined JSON element after a confirmed deletion.</returns>
		/// <exception cref="InvalidDataException">
		/// The entity tag is invalid or the provider did not confirm the deletion.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// The request failed or the provider returned an unsuccessful status.
		/// </exception>
		static async Task<JsonElement> WriteGroupAsync (HttpClient http, string token, HttpMethod method, string url,
			JsonObject? body, string? version, CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource (cancellationToken);
			using var request = new HttpRequestMessage (method, url);

			timeout.CancelAfter (TimeSpan.FromSeconds (30));
			request.Headers.Authorization = ContactAuthorization (token);

			if (version != null) {
				if (!EntityTagHeaderValue.TryParse (version, out var etag) || etag.Tag == "*")
					throw new InvalidDataException ("Invalid provider version for a contact group edit.");

				request.Headers.IfMatch.Add (etag);
			}

			if (body != null)
				request.Content = new StringContent (body.ToJsonString (), Encoding.UTF8, "application/json");

			using var response = await http.SendAsync (request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait (false);

			response.EnsureSuccessStatusCode ();

			if (method == HttpMethod.Delete) {
				if (response.StatusCode is not (System.Net.HttpStatusCode.OK or System.Net.HttpStatusCode.NoContent))
					throw new InvalidDataException ("The provider did not confirm the deletion.");

				return default;
			}

			await response.Content.LoadIntoBufferAsync (MaxPageBytes, timeout.Token).ConfigureAwait (false);
			var bytes = await response.Content.ReadAsByteArrayAsync (timeout.Token).ConfigureAwait (false);
			using var data = JsonDocument.Parse (bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });

			return data.RootElement.Clone ();
		}

		/// <summary>
		/// Creates, updates or deletes a provider group, applying only the reviewed membership differences.
		/// </summary>
		/// <remarks>
		/// A multi-request change can partially succeed. On failure the caller must reconcile with the
		/// provider rather than assuming the entire edit failed or replaying a create request.
		/// </remarks>
		/// <param name="provider">The service that owns the group.</param>
		/// <param name="token">The access token for the selected mailbox.</param>
		/// <param name="original">The reviewed group, or <see langword="null"/> when creating one.</param>
		/// <param name="replacement">The proposed group, or <see langword="null"/> to delete the original.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <param name="transport">The caller-owned HTTP client, or <see langword="null"/> to use the shared client.</param>
		/// <returns>A task whose result is the saved provider group, or <see langword="null"/> after deletion.</returns>
		/// <exception cref="ArgumentNullException">
		/// Both <paramref name="original"/> and <paramref name="replacement"/> are <see langword="null"/>.
		/// </exception>
		/// <exception cref="InvalidOperationException">
		/// The group is read-only, the proposed edit targets another group, or the provider cannot apply the
		/// requested change.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The provider does not synchronize this kind of group.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// A group identifier or version is invalid, the response identifies another group, or the
		/// provider did not return the data needed to confirm the change.
		/// </exception>
		/// <exception cref="HttpRequestException">
		/// A request to read or update the group or its membership failed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The operation was canceled or a request timed out. Earlier changes may have succeeded.
		/// </exception>
		internal static async Task<ContactGroup?> SaveGroupAsync (MailHost provider, string token, ContactGroup? original,
			ContactGroup? replacement, CancellationToken cancellationToken, HttpClient? transport = null)
		{
			var http = transport ?? client;
			var group = original ?? replacement ?? throw new ArgumentNullException (nameof (replacement));
			var before = original?.Members ?? [];
			var after = replacement?.Members ?? [];
			var added = after.Except (before).ToArray ();
			var removed = before.Except (after).ToArray ();

			if (group.IsReadOnly)
				throw new InvalidOperationException ("This contact list is read-only.");

			if (original != null && replacement != null && (original.Id != replacement.Id ||
				original.AccountId != replacement.AccountId || original.IsCategory != replacement.IsCategory))
				throw new InvalidOperationException ("The edit does not belong to this group.");

			if (provider == MailHost.Gmail && !group.IsCategory)
				return await SaveGoogleListAsync (http, token, original, replacement, added, removed, cancellationToken).ConfigureAwait (false);

			if (provider != MailHost.Microsoft365)
				throw new NotSupportedException ("This group is not synchronized.");

			if (group.IsCategory)
				return await SaveGraphCategoryAsync (http, token, original, replacement, added, removed, cancellationToken).ConfigureAwait (false);

			if (replacement == null) {
				await WriteGroupAsync (http, token, HttpMethod.Delete, GraphGroupUrl (group), null, GraphVersion (group), cancellationToken).ConfigureAwait (false);
				return null;
			}

			if (original == null || original.Name != replacement.Name) {
				var response = await WriteGroupAsync (http, token, original == null ? HttpMethod.Post : HttpMethod.Patch,
					original == null ? GraphLists : GraphGroupUrl (original), new JsonObject { ["displayName"] = replacement.Name },
					original == null ? null : GraphVersion (original), cancellationToken).ConfigureAwait (false);

				group = replacement with { Id = Required (response, "id"), Version = Required (response, "changeKey") };

				if (original != null && group.Id != original.Id)
					throw new InvalidDataException ("Unexpected Microsoft contact list.");
			}

			var url = GraphGroupUrl (group);

			foreach (var (action, members) in new[] { ("deleteMembers", removed), ("addMembers", added) }) {
				if (members.Length == 0)
					continue;

				var response = await WriteGroupAsync (http, token, HttpMethod.Post, url + "/" + action, GraphMembers (members),
					GraphVersion (group), cancellationToken).ConfigureAwait (false);

				if (Required (response, "id") != group.Id)
					throw new InvalidDataException ("Unexpected Microsoft contact list.");

				if (action == "deleteMembers" && added.Length > 0)
					group = Text (response, "changeKey") is { Length: > 0 } version ? group with { Version = version } :
						await ReadGraphListAsync (http, token, group, cancellationToken).ConfigureAwait (false);
			}

			return await ReadGraphListAsync (http, token, group, cancellationToken).ConfigureAwait (false);
		}

		/// <summary>
		/// Formats the distribution list's change key as a weak entity tag.
		/// </summary>
		/// <remarks>
		/// The tag is used to condition an Outlook write on the reviewed list version.
		/// </remarks>
		/// <param name="group">The list carrying the change key.</param>
		/// <returns>The value for the If-Match header.</returns>
		static string GraphVersion (ContactGroup group)
		{
			return "W/\"" + group.Version + "\"";
		}

		/// <summary>
		/// Builds a Graph request to add or remove distribution list members.
		/// </summary>
		/// <remarks>
		/// The provider's routing key and member identifier are distinct from the contact card ID.
		/// </remarks>
		/// <param name="changes">The recipients for a single add or remove operation.</param>
		/// <returns>The request body containing the member collection.</returns>
		static JsonObject GraphMembers (ContactGroupMember[] changes)
		{
			var members = new JsonArray ();

			foreach (var member in changes) {
				var fields = new JsonObject { ["type"] = member.Type, ["key"] = member.Address };

				if (member.MemberId.Length > 0)
					fields["memberId"] = member.MemberId;

				if (member.Name.Length > 0)
					fields["displayName"] = member.Name;

				members.Add ((JsonNode) fields);
			}

			return new JsonObject { ["members"] = members };
		}

		/// <summary>
		/// Saves a Google label and its reviewed contact assignments.
		/// </summary>
		/// <remarks>
		/// Labels accept saved contacts only. Membership changes are sent in batches, and an earlier batch may
		/// already have succeeded if a later one fails. Deleting the label preserves its contacts.
		/// </remarks>
		/// <param name="http">The HTTP client borrowed for these requests.</param>
		/// <param name="token">The access token for the selected mailbox.</param>
		/// <param name="original">The reviewed group, or <see langword="null"/> when creating one.</param>
		/// <param name="replacement">The proposed group, or <see langword="null"/> to delete the original.</param>
		/// <param name="added">The memberships to add.</param>
		/// <param name="removed">The memberships to remove.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <returns>The saved label with the requested members, or <see langword="null"/> after deletion.</returns>
		/// <exception cref="InvalidOperationException">
		/// A member is not a saved card or Google rejected one or more membership changes.
		/// </exception>
		static async Task<ContactGroup?> SaveGoogleListAsync (HttpClient http, string token, ContactGroup? original, ContactGroup? replacement,
			ContactGroupMember[] added, ContactGroupMember[] removed, CancellationToken cancellationToken)
		{
			if (replacement == null) {
				await WriteGroupAsync (http, token, HttpMethod.Delete, GoogleGroupUrl (original!.Id) + "?deleteContacts=false", null, null, cancellationToken).ConfigureAwait (false);
				return null;
			}

			foreach (var member in replacement.Members) {
				if (!member.IsReference)
					throw new InvalidOperationException ("Google labels require saved contacts.");

				EditorUrl (MailHost.Gmail, member.ContactId);
			}

			var group = replacement;

			if (original == null || original.Name != replacement.Name) {
				var contactGroup = new JsonObject { ["name"] = replacement.Name };
				var body = new JsonObject { ["contactGroup"] = contactGroup };

				if (original != null) {
					contactGroup["resourceName"] = original.Id;
					contactGroup["etag"] = original.Version;
					body["updateGroupFields"] = "name";
				}

				var response = await WriteGroupAsync (http, token, original == null ? HttpMethod.Post : HttpMethod.Put,
					original == null ? GoogleGroups : GoogleGroupUrl (original.Id), body, null, cancellationToken).ConfigureAwait (false);

				group = GoogleList (group.AccountId, response) with { Members = replacement.Members };

				if (original != null && group.Id != original.Id)
					throw new InvalidDataException ("Unexpected Google contact list.");
			}

			foreach (var chunk in added.Concat (removed).Chunk (1000)) {
				var body = new JsonObject {
					["resourceNamesToAdd"] = new JsonArray (chunk.Intersect (added).Select (member => (JsonNode?) member.ContactId).ToArray ()),
					["resourceNamesToRemove"] = new JsonArray (chunk.Intersect (removed).Select (member => (JsonNode?) member.ContactId).ToArray ())
				};
				var result = await WriteGroupAsync (http, token, HttpMethod.Post, GoogleGroupUrl (group.Id) + "/members:modify",
					body, null, cancellationToken).ConfigureAwait (false);

				if ((result.TryGetProperty ("notFoundResourceNames", out var missing) && missing.GetArrayLength () > 0) ||
					(result.TryGetProperty ("canNotRemoveLastContactGroupResourceNames", out var rejected) && rejected.GetArrayLength () > 0))
					throw new InvalidOperationException ("Google could not update all list members.");
			}

			return group;
		}

		/// <summary>
		/// Updates an Outlook master category and its assignments.
		/// </summary>
		/// <remarks>
		/// Each changed contact is read before writing so the patch preserves its other categories and display
		/// name. Removing the definition follows the assignment changes. Earlier writes survive a later
		/// failure.
		/// </remarks>
		/// <param name="http">The HTTP client borrowed for these requests.</param>
		/// <param name="token">The access token for the selected mailbox.</param>
		/// <param name="original">The reviewed group, or <see langword="null"/> when creating one.</param>
		/// <param name="replacement">The proposed group, or <see langword="null"/> to delete the original.</param>
		/// <param name="added">The memberships to add.</param>
		/// <param name="removed">The memberships to remove.</param>
		/// <param name="cancellationToken">The token that cancels the operation.</param>
		/// <returns>The updated category with its members, or <see langword="null"/> after deletion.</returns>
		/// <exception cref="InvalidOperationException">
		/// The edit attempts to rename an existing Outlook category.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The category identity is unexpected or a contact's current assignments cannot be read.
		/// </exception>
		static async Task<ContactGroup?> SaveGraphCategoryAsync (HttpClient http, string token, ContactGroup? original, ContactGroup? replacement,
			ContactGroupMember[] added, ContactGroupMember[] removed, CancellationToken cancellationToken)
		{
			var group = original ?? replacement!;

			if (original != null && replacement != null && original.Name != replacement.Name)
				throw new InvalidOperationException ("Outlook does not support renaming a category.");

			if (replacement != null && (original == null || original.Color != replacement.Color)) {
				var body = new JsonObject { ["color"] = replacement.Color };

				if (original == null)
					body["displayName"] = replacement.Name;

				var response = await WriteGroupAsync (http, token, original == null ? HttpMethod.Post : HttpMethod.Patch,
					original == null ? GraphCategories : GraphGroupUrl (original), body, null, cancellationToken).ConfigureAwait (false);

				group = GraphGroup (group.AccountId, response, true);

				if ((original != null && original.Id != group.Id) || group.Name != replacement.Name)
					throw new InvalidDataException ("Unexpected Outlook category.");
			}

			foreach (var (member, add) in added.Select (membership => (membership, true)).Concat (removed.Select (membership => (membership, false)))) {
				var url = EditorUrl (MailHost.Microsoft365, member.ContactId);
				using var data = await ReadPageAsync (http, url + "?$select=id,changeKey,displayName,categories", token, cancellationToken).ConfigureAwait (false);
				var item = data.RootElement;

				if (Required (item, "id") != member.ContactId || !item.TryGetProperty ("categories", out var categories) || categories.ValueKind != JsonValueKind.Array)
					throw new InvalidDataException ("Cannot read the current Outlook categories.");

				var names = GraphCategoryNames (item).ToHashSet (StringComparer.OrdinalIgnoreCase);
				var version = Text (item, "@odata.etag") ?? "W/\"" + Required (item, "changeKey") + "\"";

				if (add ? names.Add (group.Name) : names.Remove (group.Name)) {
					var patch = new JsonObject {
						["categories"] = new JsonArray (names.Select (name => (JsonNode?) name).ToArray ())
					};

					// Graph can regenerate a custom display name when updating unrelated fields.
					if (Text (item, "displayName") is { } displayName)
						patch["displayName"] = displayName;

					await WriteGroupAsync (http, token, HttpMethod.Patch, url, patch, version, cancellationToken).ConfigureAwait (false);
				}
			}

			if (replacement == null) {
				await WriteGroupAsync (http, token, HttpMethod.Delete, GraphGroupUrl (group), null, null, cancellationToken).ConfigureAwait (false);
				return null;
			}

			return group with { Members = replacement.Members };
		}
	}
}
