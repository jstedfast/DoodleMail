// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// The buttons a <see cref="MessageBox"/> offers.
	/// </summary>
	/// <remarks>
	/// The first button in each set is the default unless the caller specifies another result.
	/// </remarks>
	internal enum MessageBoxButton
	{
		/// <summary>
		/// A single OK button.
		/// </summary>
		OK,

		/// <summary>
		/// OK and Cancel.
		/// </summary>
		OKCancel,

		/// <summary>
		/// Yes, No and Cancel.
		/// </summary>
		YesNoCancel,

		/// <summary>
		/// Yes and No.
		/// </summary>
		YesNo,
	}

	/// <summary>
	/// The symbol a <see cref="MessageBox"/> shows beside its text.
	/// </summary>
	/// <remarks>
	/// The symbol does not determine the available choices or the default button.
	/// </remarks>
	internal enum MessageBoxImage
	{
		/// <summary>
		/// No symbol.
		/// </summary>
		None,

		/// <summary>
		/// An error symbol.
		/// </summary>
		Error,

		/// <summary>
		/// A question mark.
		/// </summary>
		Question,

		/// <summary>
		/// An exclamation mark.
		/// </summary>
		Warning,

		/// <summary>
		/// An information symbol.
		/// </summary>
		Information,
	}

	/// <summary>
	/// The button that closed a <see cref="MessageBox"/>.
	/// </summary>
	/// <remarks>
	/// Closing the window without choosing a button returns Cancel when available, OK for a single
	/// acknowledgment button, and None for a Yes/No question.
	/// </remarks>
	internal enum MessageBoxResult
	{
		/// <summary>
		/// A Yes/No question was dismissed without an answer.
		/// </summary>
		None,

		/// <summary>
		/// The OK button or dismissal of an OK-only message.
		/// </summary>
		OK,

		/// <summary>
		/// The Cancel button or dismissal of a message offering Cancel.
		/// </summary>
		Cancel,

		/// <summary>
		/// The Yes button.
		/// </summary>
		Yes,

		/// <summary>
		/// The No button.
		/// </summary>
		No,
	}

	/// <summary>
	/// Shows modal message boxes with the same choices as the WPF message box, but asynchronously.
	/// </summary>
	/// <remarks>
	/// Avalonia dialogs do not block the calling thread, so callers <c>await</c> the result. Code that previously
	/// decided synchronously inside a <c>Closing</c> handler must cancel the close first and close again after the answer.
	/// </remarks>
	internal static class MessageBox
	{
		/// <summary>
		/// Shows a message box and returns the button the user chose.
		/// </summary>
		/// <remarks>
		/// If no visible owner is available, the message appears as a standalone window.
		/// In either case the task completes only when the window closes.
		/// </remarks>
		/// <param name="owner">The window to center on and block; <see langword="null"/> uses the main window.</param>
		/// <param name="text">The message.</param>
		/// <param name="caption">The title bar text.</param>
		/// <param name="button">Which buttons to offer.</param>
		/// <param name="image">Which symbol to show.</param>
		/// <param name="defaultResult">The button activated by Enter; <see cref="MessageBoxResult.None"/> picks the first.</param>
		/// <returns>A task yielding the chosen button or the dismissal result for the offered choices.</returns>
		/// <exception cref="ArgumentOutOfRangeException">
		/// <paramref name="button"/> does not identify a supported set of choices.
		/// </exception>
		internal static async Task<MessageBoxResult> ShowAsync (Window? owner, string text, string caption = "Doodle Mail",
			MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None,
			MessageBoxResult defaultResult = MessageBoxResult.None)
		{
			owner ??= (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

			var choices = button switch {
				MessageBoxButton.OK => new[] { MessageBoxResult.OK },
				MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
				MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
				MessageBoxButton.YesNoCancel => new[] { MessageBoxResult.Yes, MessageBoxResult.No, MessageBoxResult.Cancel },
				_ => throw new ArgumentOutOfRangeException (nameof (button))
			};
			var cancel = choices.Contains (MessageBoxResult.Cancel) ? MessageBoxResult.Cancel :
				choices.Length == 1 ? choices[0] : MessageBoxResult.None;
			var result = cancel;
			var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
			var window = new Window {
				Title = caption,
				SizeToContent = SizeToContent.WidthAndHeight,
				CanResize = false,
				ShowInTaskbar = owner == null,
				WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
				MinWidth = 320,
				MaxWidth = 560,
			};

			foreach (var choice in choices) {
				var face = new Button {
					Content = Label (choice),
					MinWidth = 80,
					HorizontalContentAlignment = HorizontalAlignment.Center,
					IsDefault = defaultResult == MessageBoxResult.None ? choice == choices[0] : choice == defaultResult,
					IsCancel = choice == cancel,
				};

				face.Click += (_, _) => {
					result = choice;
					window.Close ();
				};
				buttons.Children.Add (face);
			}

			var message = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
			var body = new DockPanel { Margin = new Thickness (20, 20, 20, 16) };
			var footer = new Border {
				Padding = new Thickness (20, 12),
				Child = buttons,
			};

			footer.Bind (Border.BackgroundProperty, footer.GetResourceObservable ("SolidBackgroundFillColorBaseBrush"));

			if (Symbol (image) is { } glyph) {
				var badge = new Border {
					Width = 32, Height = 32, CornerRadius = new CornerRadius (16), Margin = new Thickness (0, 0, 14, 0),
					VerticalAlignment = VerticalAlignment.Top, Background = glyph.Fill,
					Child = new TextBlock {
						Text = glyph.Text, Foreground = Brushes.White, FontWeight = FontWeight.Bold, FontSize = 18,
						HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
					}
				};

				DockPanel.SetDock (badge, Dock.Left);
				body.Children.Add (badge);
			}

			body.Children.Add (new ScrollViewer {
				Content = message, MaxHeight = 400, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
			});

			var layout = new DockPanel ();

			DockPanel.SetDock (footer, Dock.Bottom);
			layout.Children.Add (footer);
			layout.Children.Add (body);
			window.Content = layout;
			window.KeyDown += (_, args) => {
				if (args.Key == Key.C && args.KeyModifiers == KeyModifiers.Control && message.SelectedText.Length == 0) {
					// Like Windows message boxes, Ctrl+C copies the whole message when nothing is selected.
					window.Clipboard?.SetTextAsync ($"{caption}\n\n{text}");
					args.Handled = true;
				}
			};

			if (owner != null && owner.IsVisible)
				await window.ShowDialog (owner);
			else
				await ShowStandaloneAsync (window);

			return result;
		}

		static Task ShowStandaloneAsync (Window window)
		{
			var closed = new TaskCompletionSource ();

			window.Closed += (_, _) => closed.TrySetResult ();
			window.Show ();

			return closed.Task;
		}

		static string Label (MessageBoxResult choice)
		{
			return choice switch {
				MessageBoxResult.OK => "OK",
				MessageBoxResult.Cancel => "Cancel",
				MessageBoxResult.Yes => "_Yes",
				MessageBoxResult.No => "_No",
				_ => choice.ToString ()
			};
		}

		static (string Text, IBrush Fill)? Symbol (MessageBoxImage image)
		{
			return image switch {
				MessageBoxImage.Error => ("✕", new SolidColorBrush (Color.FromRgb (0xC4, 0x2B, 0x1C))),
				MessageBoxImage.Warning => ("!", new SolidColorBrush (Color.FromRgb (0xC1, 0x7A, 0x00))),
				MessageBoxImage.Question => ("?", new SolidColorBrush (Color.FromRgb (0x00, 0x67, 0xC0))),
				MessageBoxImage.Information => ("i", new SolidColorBrush (Color.FromRgb (0x00, 0x67, 0xC0))),
				_ => null
			};
		}
	}
}
