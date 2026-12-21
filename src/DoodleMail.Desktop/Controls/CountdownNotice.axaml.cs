// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Controls;
using Avalonia.Threading;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers two nonmodal actions until an absolute deadline.
	/// </summary>
	/// <remarks>
	/// Each notice owns its countdown. The timer only updates the display; it never schedules work.
	/// </remarks>
	internal partial class CountdownNotice : UserControl
	{
		readonly TaskCompletionSource<bool?> choice = new TaskCompletionSource<bool?> (TaskCreationOptions.RunContinuationsAsynchronously);
		readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds (100) };
		readonly Func<int, string> format;
		readonly DateTimeOffset deadline;
		int seconds;

		/// <summary>
		/// Creates a notice for a single pending action.
		/// </summary>
		/// <remarks>
		/// The host adds the notice to its overlay and removes it when <see cref="WaitAsync"/> completes.
		/// </remarks>
		/// <param name="title">Identifies the item affected by the actions.</param>
		/// <param name="deadline">Instant at which the choices expire.</param>
		/// <param name="duration">Full interval represented by the progress bar.</param>
		/// <param name="format">Formats the remaining whole seconds, rounded up.</param>
		/// <param name="primary">Primary button label.</param>
		/// <param name="secondary">Secondary button label.</param>
		internal CountdownNotice (string title, DateTimeOffset deadline, TimeSpan duration, Func<int, string> format, string primary, string secondary)
		{
			InitializeComponent ();

			this.deadline = deadline;
			this.format = format;
			Title.Text = title;
			Progress.Maximum = duration.TotalSeconds;
			Primary.Content = primary;
			Secondary.Content = secondary;
			Primary.Click += (_, _) => Choose (true);
			Secondary.Click += (_, _) => Choose (false);
			timer.Tick += (_, _) => UpdateCountdown ();
		}

		void Choose (bool primary)
		{
			choice.TrySetResult (DateTimeOffset.UtcNow < deadline ? primary : null);
		}

		void UpdateCountdown ()
		{
			var remaining = (deadline - DateTimeOffset.UtcNow).TotalSeconds;
			var next = (int) Math.Ceiling (remaining);

			if (remaining <= 0) {
				choice.TrySetResult (null);
				return;
			}

			Progress.Value = remaining;
			if (seconds != next) {
				seconds = next;
				Remaining.Text = format (seconds);
			}
		}

		/// <summary>
		/// Updates the countdown until a button is clicked, time runs out or the host shuts down.
		/// </summary>
		/// <param name="cancellationToken">Dismisses the notice without choosing an action.</param>
		/// <returns>True for the primary action, false for the secondary action, or null on dismissal or expiry.</returns>
		internal async Task<bool?> WaitAsync (CancellationToken cancellationToken)
		{
			using var registration = cancellationToken.Register (() => choice.TrySetResult (null));

			UpdateCountdown ();
			timer.Start ();

			try {
				return await choice.Task;
			} finally {
				timer.Stop ();
			}
		}
	}
}
