// SPDX-License-Identifier: GPL-3.0-only

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static DoodleMail.Desktop.SearchRefinement;

namespace DoodleMail.Desktop {
	public partial class MainWindow
	{
		(Choice Choice, int Count, string Label)[] dateBars = [];
		int dateAnchor = -1, datePreview = -1;
		IPointer? datePointer;

		static Grid CreateDateColumn ()
		{
			var column = new Grid { Background = Brushes.Transparent };

			column.Children.Add (new Border {
				CornerRadius = new CornerRadius (2, 2, 0, 0), MaxWidth = 32,
				VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness (2, 0, 2, 22)
			});
			column.Children.Add (new TextBlock {
				FontSize = 11, Height = 20, TextAlignment = TextAlignment.Center, IsHitTestVisible = false,
				VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness (-12, 0)
			});

			return column;
		}

		void ShowDateHistogram (KeyValuePair<Choice, int>[] counts)
		{
			var bars = DateBars (counts);
			var columns = DateColumns.Children;

			// A count update can keep the current gesture, but a new time scale cannot.
			if (!bars.Select (bar => bar.Choice).SequenceEqual (dateBars.Select (bar => bar.Choice))) {
				datePointer?.Capture (null);
				PreviewDateBars (-1);
			}

			dateBars = bars;
			DateHistogram.IsVisible = bars.Length > 0;

			if (columns.Count > bars.Length)
				columns.RemoveRange (bars.Length, columns.Count - bars.Length);

			if (bars.Length == 0)
				return;

			int peak = bars.Max (bar => bar.Count);
			int stride = bars[0].Choice.Range?.Start.Year == bars[^1].Choice.Range?.End.Year ? 1 : (bars.Length + 5) / 6;

			for (int i = 0; i < bars.Length; i++) {
				var (choice, count, label) = bars[i];

				if (i == columns.Count)
					columns.Add (CreateDateColumn ());

				var column = (Grid) columns[i];

				column.Children[0].Height = count == 0 ? 0 : Math.Max (3, Math.Round (64.0 * count / peak));
				((TextBlock) column.Children[1]).Text = (bars.Length - 1 - i) % stride == 0 ? label : null;
				column.Classes.Set ("populated", count > 0);
				ToolTip.SetTip (column, $"{choice.Label} \u00b7 {count:N0} {(count == 1 ? "message" : "messages")}");
			}
		}

		int DateBarAt (PointerEventArgs e)
		{
			var point = e.GetPosition (DateColumns);

			for (int i = 0; i < DateColumns.Children.Count; i++) {
				if (DateColumns.Children[i].Bounds.ContainsExclusive (point))
					return i;
			}

			return -1;
		}

		void PreviewDateBars (int index)
		{
			int anchor = dateAnchor < 0 ? index : dateAnchor;
			int first = Math.Min (index, anchor), last = Math.Max (index, anchor);
			var start = index < 0 ? null : dateBars[first].Choice.Range?.Start;
			var end = index < 0 ? null : dateBars[last].Choice.Range?.End;

			datePreview = index;

			for (int i = 0; i < DateColumns.Children.Count; i++)
				DateColumns.Children[i].Classes.Set ("preview", index >= 0 && i >= first && i <= last);

			foreach (var item in RefinementDates.Children) {
				if (item is Button { Content: DockPanel { Tag: ChoiceDisplay { Choice.Range: { } range } } })
					item.Classes.Set ("preview", range.Start >= start && range.End <= end);
			}
		}

		void OnDateBarPressed (object? sender, PointerPressedEventArgs e)
		{
			int index = DateBarAt (e);

			if (datePointer != null || index < 0 || dateBars[index].Count == 0 || !e.GetCurrentPoint (DateColumns).Properties.IsLeftButtonPressed)
				return;

			datePointer = e.Pointer;
			dateAnchor = index;
			datePointer.Capture (DateColumns);
			PreviewDateBars (index);
			e.Handled = true;
		}

		void OnDateBarMoved (object? sender, PointerEventArgs e)
		{
			int index = DateBarAt (e);

			if (index != datePreview && (datePointer == null || datePointer == e.Pointer))
				PreviewDateBars (index);
		}

		void OnDateBarExited (object? sender, PointerEventArgs e)
		{
			PreviewDateBars (-1);
		}

		void OnDateBarCaptureLost (object? sender, PointerCaptureLostEventArgs e)
		{
			datePointer = null;
			dateAnchor = -1;
			PreviewDateBars (-1);
		}

		void OnDateBarReleased (object? sender, PointerReleasedEventArgs e)
		{
			if (datePointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left)
				return;

			int index = DateBarAt (e);
			int anchor = dateAnchor;

			e.Pointer.Capture (null);
			e.Handled = true;

			if (index < 0 || dateBars[Math.Min (anchor, index)].Choice.Range is not { } first ||
				dateBars[Math.Max (anchor, index)].Choice.Range is not { } last)
				return;

			if (first.Parent?.Range is { } current && current.Start == first.Start && current.End == last.End)
				return;

			SelectRefinementDate (DateChoice (first.Start, last.End, first.Parent));
		}
	}
}
