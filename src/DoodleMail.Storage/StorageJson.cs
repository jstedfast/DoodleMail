// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;

namespace DoodleMail.Storage {
	/// <summary>
	/// Generates the serialization code for JSON stored in the message cache, so it works without runtime reflection.
	/// </summary>
	[JsonSerializable (typeof (string[]))]
	[JsonSerializable (typeof (ContactField[]))]
	[JsonSerializable (typeof (ContactGroupMember[]))]
	internal sealed partial class StorageJson : JsonSerializerContext
	{
	}
}
