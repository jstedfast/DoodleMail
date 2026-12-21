// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Frames a local picture for a contact. Applying returns cropped bytes to the editor without saving the contact.
	/// </summary>
	/// <remarks>
	/// The circular guide previews how an avatar will appear, but the result is a square JPEG.
	/// Canceling leaves the editor's picture unchanged.
	/// </remarks>
	internal partial class ContactPictureWindow : Window
	{
		readonly CancellationTokenSource lifetime = new CancellationTokenSource ();
		ContactPictureCrop? crop;
		Bitmap? preview;
		Point? drag;
		IPointer? pointer;
		int generation;
		bool changed;

		/// <summary>
		/// Opens on the contact's own picture when available. Sender or directory fallbacks are never used as editable source bytes.
		/// </summary>
		/// <remarks>
		/// The initial read starts when the window opens. A replacement chosen while the read is in
		/// progress takes precedence. Closing cancels the read and releases the preview images.
		/// </remarks>
		/// <param name="contact">The contact to show as an avatar, or <see langword="null"/> for a new contact without a preview.</param>
		/// <param name="readPicture">Reads the editable picture with the window's cancellation token, returning <see langword="null"/> if absent.</param>
		internal ContactPictureWindow (CachedContact? contact, Func<CancellationToken, Task<byte[]?>> readPicture)
		{
			InitializeComponent ();

			Avatar.Content = contact;
			Avatar.IsVisible = contact != null;
			Zoom.ValueChanged += (_, _) => {
				crop?.SetZoom (Zoom.Value);
				UpdatePreview ();
			};
			Viewport.PointerCaptureLost += (_, _) => { pointer = null; drag = null; };
			DragDrop.SetAllowDrop (Stage, true);
			DragDrop.AddDragOverHandler (Stage, OnDragOver);
			DragDrop.AddDropHandler (Stage, OnDrop);
			Opened += async (_, _) => await LoadAsync (async () => {
				var bytes = await readPicture (lifetime.Token);
				return bytes == null ? null : await Task.Run (() => ContactPictureCrop.Decode (bytes), lifetime.Token);
			}, false);
			Closed += (_, _) => {
				generation++;
				lifetime.Cancel ();
				lifetime.Dispose ();
				Preview.Source = null;
				preview?.Dispose ();
				crop?.Dispose ();
			};
		}

		async Task LoadAsync (Func<Task<ContactPictureCrop?>> load, bool replacement)
		{
			int request = ++generation;
			ContactPictureCrop? loaded = null;

			Notice.Text = "Loading picture...";
			Viewport.IsEnabled = ZoomRow.IsEnabled = Apply.IsEnabled = false;

			try {
				loaded = await load ();
				if (request != generation)
					return;

				Notice.Text = "";
				if (loaded == null)
					return;

				var pixels = loaded.Pixels;
				var bitmap = new Bitmap (PixelFormats.Bgra8888, AlphaFormat.Premul, pixels.GetPixels (),
					new PixelSize (pixels.Width, pixels.Height), new Vector (96, 96), pixels.RowBytes);

				Preview.Source = bitmap;
				preview?.Dispose ();
				preview = bitmap;
				crop?.Dispose ();
				crop = loaded;
				loaded = null;
				Zoom.Value = 1;

				UpdatePreview ();
				changed = replacement;
				EmptyState.IsVisible = false;
				Viewport.IsVisible = ZoomRow.IsVisible = Change.IsVisible = true;
				Notice.Text = "Drag the picture or use the arrow keys to position it inside the circle.";
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				if (request == generation)
					Notice.Text = "Cannot load picture: " + ex.Message;
			} finally {
				loaded?.Dispose ();

				if (request == generation) {
					Viewport.IsEnabled = ZoomRow.IsEnabled = true;
					Apply.IsEnabled = changed;

					if (crop != null)
						Viewport.Focus ();
				}
			}
		}

		void UpdatePreview ()
		{
			if (crop == null || preview == null)
				return;

			var area = crop.Area;
			double scale = Stage.Width / area.Width;

			Preview.Width = preview.PixelSize.Width * scale;
			Preview.Height = preview.PixelSize.Height * scale;
			Canvas.SetLeft (Preview, -area.Left * scale);
			Canvas.SetTop (Preview, -area.Top * scale);
			changed = Apply.IsEnabled = true;
		}

		async void OnChoose (object? sender, RoutedEventArgs e)
		{
			try {
				var files = await StorageProvider.OpenFilePickerAsync (new FilePickerOpenOptions {
					Title = "Choose a contact picture",
					FileTypeFilter = [new FilePickerFileType ("JPEG or PNG picture") {
						Patterns = ["*.jpg", "*.jpeg", "*.jfif", "*.png"], MimeTypes = ["image/jpeg", "image/png"]
					}]
				});
				using var file = files.FirstOrDefault ();

				if (file != null && IsVisible)
					await LoadFileAsync (file);
			} catch (Exception ex) when (AddressSuggestions.IsSyncError (ex)) {
				Notice.Text = "Cannot choose picture: " + ex.Message;
			}
		}

		Task LoadFileAsync (IStorageFile file)
		{
			return LoadAsync (async () => {
				var path = file.TryGetLocalPath () ?? throw new NotSupportedException ("Choose a local picture file.");
				return await Task.Run (() => ContactPictureCrop.Open (path), lifetime.Token);
			}, true);
		}

		void OnDragOver (object? sender, DragEventArgs e)
		{
			e.DragEffects = e.DataTransfer.Contains (DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
			e.Handled = true;
		}

		async void OnDrop (object? sender, DragEventArgs e)
		{
			e.Handled = true;

			if (e.DataTransfer.TryGetFiles ()?.ToArray () is [IStorageFile file])
				await LoadFileAsync (file);
			else
				Notice.Text = "Drop one JPEG or PNG file.";
		}

		void OnPress (object? sender, PointerPressedEventArgs e)
		{
			if (pointer != null || !e.GetCurrentPoint (Viewport).Properties.IsLeftButtonPressed)
				return;

			Viewport.Focus ();
			pointer = e.Pointer;
			drag = e.GetPosition (Viewport);
			pointer.Capture (Viewport);
			e.Handled = true;
		}

		void OnMove (object? sender, PointerEventArgs e)
		{
			if (e.Pointer != pointer || drag is not { } last || crop == null)
				return;

			var point = e.GetPosition (Viewport);
			var delta = point - last;

			drag = point;
			crop.Pan (delta.X / Viewport.Bounds.Width, delta.Y / Viewport.Bounds.Height);
			UpdatePreview ();
			e.Handled = true;
		}

		void OnRelease (object? sender, PointerReleasedEventArgs e)
		{
			if (e.Pointer == pointer)
				e.Pointer.Capture (null);
		}

		void OnPanKey (object? sender, KeyEventArgs e)
		{
			if (crop == null || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down))
				return;

			const double step = 0.025;

			crop.Pan (e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0,
				e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0);
			UpdatePreview ();
			e.Handled = true;
		}

		void OnApply (object? sender, RoutedEventArgs e)
		{
			try {
				if (crop != null && Apply.IsEnabled)
					Close (crop.Encode ());
			} catch (InvalidDataException ex) {
				Notice.Text = ex.Message;
			}
		}

		void OnCancel (object? sender, RoutedEventArgs e) => Close ();
	}
}
