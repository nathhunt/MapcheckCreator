using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using SrsMcPsqa.App.Views;

namespace SrsMcPsqa.App.Infrastructure
{
    public enum RowStatus { None, Good, Caution, Bad }

    /// <summary>One row of a dialog's table: status dot, label, detail (secondary), value (right, coloured by status).</summary>
    public sealed class DialogRow
    {
        public DialogRow(string label, string detail = "", string value = "", RowStatus status = RowStatus.None)
        {
            Label = label; Detail = detail; Value = value; Status = status;
        }
        public string Label { get; }
        public string Detail { get; }
        public string Value { get; }
        public RowStatus Status { get; }
        public bool HasDot => Status != RowStatus.None;
        public System.Windows.Media.Brush Brush => Status switch
        {
            RowStatus.Good => StatusBrushConverter.Good,
            RowStatus.Caution => StatusBrushConverter.Caution,
            RowStatus.Bad => StatusBrushConverter.Bad,
            _ => System.Windows.Media.Brushes.Transparent,
        };
        public override string ToString() => string.Join(" ", new[] { Label, Detail, Value }.Where(x => x.Length > 0));
    }

    /// <summary>Error, confirmation and information dialogs (Fluent styled, with "copy details").</summary>
    public interface IDialogService
    {
        void ShowError(string title, string message, Exception? exception = null);
        void ShowInfo(string title, string message, IReadOnlyList<DialogRow>? rows = null, string? note = null);
        bool Confirm(string title, string message, string confirmText = "OK", bool danger = false,
            IReadOnlyList<DialogRow>? rows = null, string? note = null);

        /// <summary>"Change plans" dialog for the planning screen; true = re-optimise.</summary>
        bool ShowChangePlans(object planningViewModel);
    }

    public sealed class DialogService : IDialogService
    {
        /// <summary>Active visible window, else the visible main window, else none (an owner must already be shown).</summary>
        private static Window? Owner
        {
            get
            {
                var app = Application.Current;
                if (app == null) return null;
                return app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                       ?? (app.MainWindow is Window m && m.IsVisible ? m : null);
            }
        }

        public void ShowError(string title, string message, Exception? exception = null)
        {
            Log.Error($"{title}: {message}", exception);
            var details = exception == null ? message : $"{message}{Environment.NewLine}{Environment.NewLine}{exception}";
            new MessageDialog(title, message, details, MessageDialogKind.Error, "OK", null) { Owner = Owner }.ShowDialog();
        }

        public void ShowInfo(string title, string message, IReadOnlyList<DialogRow>? rows = null, string? note = null)
        {
            Log.Info($"Dialog shown: {title}: {message.Replace(Environment.NewLine, " | ")}{RowsForLog(rows)}{(note != null ? " | " + note : "")}");
            new MessageDialog(title, message, null, MessageDialogKind.Info, "OK", null, rows, note) { Owner = Owner }.ShowDialog();
        }

        private static string RowsForLog(IReadOnlyList<DialogRow>? rows) =>
            rows == null || rows.Count == 0 ? "" : " | " + string.Join(" | ", rows.Select(r => r.ToString()));

        public bool ShowChangePlans(object planningViewModel) =>
            new ChangePlansDialog { DataContext = planningViewModel, Owner = Owner }.ShowDialog() == true;

        public bool Confirm(string title, string message, string confirmText = "OK", bool danger = false,
            IReadOnlyList<DialogRow>? rows = null, string? note = null)
        {
            var d = new MessageDialog(title, message, null, danger ? MessageDialogKind.Warning : MessageDialogKind.Question, confirmText, "Cancel", rows, note) { Owner = Owner };
            bool ok = d.ShowDialog() == true;
            Log.Info($"Confirm '{title}': {(ok ? confirmText : "Cancel")}. Message: {message.Replace(Environment.NewLine, " | ")}{RowsForLog(rows)}{(note != null ? " | " + note : "")}");
            return ok;
        }
    }
}
