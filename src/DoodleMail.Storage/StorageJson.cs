// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace DoodleMail.Storage {
	/// <summary>
	/// Supplies generated JSON metadata for the message cache and address books.
	/// </summary>
	/// <remarks>
	/// The stores serialize arrays of strings, labeled contact fields and group members without
	/// runtime reflection. Their serialized shape is shared by readers and writers across sessions.
	/// </remarks>
	[JsonSerializable (typeof (string[]))]
	[JsonSerializable (typeof (long[]))]
	[JsonSerializable (typeof (int[]))]
	[JsonSerializable (typeof (ContactField[]))]
	[JsonSerializable (typeof (ContactGroupMember[]))]
	internal sealed partial class StorageJson : JsonSerializerContext
	{
	}
}
