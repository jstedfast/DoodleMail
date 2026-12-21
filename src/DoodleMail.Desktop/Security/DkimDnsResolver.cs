// SPDX-License-Identifier: GPL-3.0-only

using DnsClient;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Looks up DKIM keys using the system-configured DNS servers.
	/// </summary>
	internal sealed class DkimDnsResolver : IDnsResolver
	{
		readonly LookupClient client = new LookupClient ();

		/// <summary>
		/// Looks up TXT records, keeping separate answers distinct.
		/// </summary>
		/// <param name="domain">Fully qualified signing key name.</param>
		/// <param name="cancellationToken">Cancels the lookup.</param>
		/// <returns>The DNS status and any complete TXT records.</returns>
		/// <exception cref="OperationCanceledException">
		/// The lookup was canceled.
		/// </exception>
		public DnsTxtResponse QueryTxt (string domain, CancellationToken cancellationToken = default)
		{
			return QueryTxtAsync (domain, cancellationToken).GetAwaiter ().GetResult ();
		}

		/// <summary>
		/// Asynchronously looks up TXT records, joining the strings within each answer.
		/// </summary>
		/// <param name="domain">Fully qualified signing key name.</param>
		/// <param name="cancellationToken">Cancels the lookup.</param>
		/// <returns>The records, a missing domain, or a temporary DNS failure.</returns>
		/// <exception cref="OperationCanceledException">
		/// The lookup was canceled.
		/// </exception>
		public async Task<DnsTxtResponse> QueryTxtAsync (string domain, CancellationToken cancellationToken = default)
		{
			try {
				var response = await client.QueryAsync (domain, QueryType.TXT, cancellationToken: cancellationToken).ConfigureAwait (false);

				return response.Header.ResponseCode switch {
					DnsHeaderResponseCode.NoError => new DnsTxtResponse (response.Answers.TxtRecords ().Select (record => string.Concat (record.Text))),
					DnsHeaderResponseCode.NotExistentDomain => new DnsTxtResponse (DnsQueryStatus.NonExistentDomain),
					_ => new DnsTxtResponse (DnsQueryStatus.TemporaryFailure)
				};
			} catch (DnsResponseException) {
				return new DnsTxtResponse (DnsQueryStatus.TemporaryFailure);
			}
		}
	}
}
