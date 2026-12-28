using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MuseLauncher.Core;

namespace MuseLauncher;

public partial class MainWindow
{
    private const string AccountOrderFormat = "MuseLauncher.AccountOrder";
    private Point? accountDragStart;
    private long? draggingAccountId;
    private bool suppressAccountClick;

    private void AttachAccountOrderHandlers(Border row, Account account)
    {
        row.AllowDrop = true;
        row.ToolTip = Strings.DragReorderHint;
        var normalBrush = row.BorderBrush;
        var normalThickness = row.BorderThickness;
        void ResetMarker()
        {
            row.BorderBrush = normalBrush;
            row.BorderThickness = normalThickness;
        }
        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            suppressAccountClick = false;
            accountDragStart = !credentialTransferBusy && !closing && editId < 0 && confirmDelId < 0
                && CanDragAccount(account)
                && !IsButtonSource(e.OriginalSource as DependencyObject) ? e.GetPosition(row) : null;
        };
        row.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || accountDragStart is not Point start
                || draggingAccountId != null || credentialTransferBusy || closing) return;
            var position = e.GetPosition(row);
            if (Math.Abs(position.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(position.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            accountDragStart = null;
            draggingAccountId = account.Id;
            suppressAccountClick = true;
            try
            {
                DragDrop.DoDragDrop(row, new DataObject(AccountOrderFormat, account.Id), DragDropEffects.Move);
            }
            finally
            {
                draggingAccountId = null;
                ResetMarker();
                RenderAccounts();
            }
            e.Handled = true;
        };
        row.DragOver += (_, e) =>
        {
            if (!CanMoveAccount(e.Data, account.Id)) { e.Effects = DragDropEffects.None; return; }
            var after = e.GetPosition(row).Y >= row.ActualHeight / 2;
            row.BorderBrush = AccentBrush;
            row.BorderThickness = after ? new Thickness(0, 0, 0, 3) : new Thickness(0, 3, 0, 0);
            var position = e.GetPosition(AccountScroller);
            if (position.Y < 28) AccountScroller.ScrollToVerticalOffset(AccountScroller.VerticalOffset - 12);
            else if (position.Y > AccountScroller.ActualHeight - 28)
                AccountScroller.ScrollToVerticalOffset(AccountScroller.VerticalOffset + 12);
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        };
        row.DragLeave += (_, _) => ResetMarker();
        row.Drop += (_, e) =>
        {
            try
            {
                if (!CanMoveAccount(e.Data, account.Id)) { e.Effects = DragDropEffects.None; return; }
                var after = e.GetPosition(row).Y >= row.ActualHeight / 2;
                MoveAccount(draggingAccountId!.Value, account.Id, after);
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
            finally { ResetMarker(); }
        };
    }

    /// <summary>拖动分区（与 Pods 一致）：置顶区内可拖且不可移出；自定义模式非置顶可拖但不进置顶区；
    /// 默认重置＋额度模式非置顶不拖（顺序由额度决定）。</summary>
    private bool CanDragAccount(Account account)
        => account.Pinned || store.GetAccountSortMode() == AccountOrdering.ModeCustom;

    private bool CanMoveAccount(IDataObject data, long targetId)
    {
        if (closing || credentialTransferBusy || changingAccounts.Count > 0
            || draggingAccountId is not long sourceId || sourceId == targetId
            || !data.GetDataPresent(AccountOrderFormat)
            || data.GetData(AccountOrderFormat) is not long value || value != sourceId)
            return false;
        var source = store.FindById(sourceId);
        var target = store.FindById(targetId);
        if (source == null || target == null) return false;
        // 同区才可落：置顶↔置顶、非置顶↔非置顶（后者仅自定义模式能起拖）。
        return source.Pinned == target.Pinned && CanDragAccount(source);
    }

    internal void MoveAccount(long id, long targetId, bool after)
    {
        if (closing || credentialTransferBusy || changingAccounts.Count > 0) return;
        try
        {
            store.Move(id, targetId, after);
            RenderAccounts();
        }
        catch (Exception ex) { ReportOperationFailure(Strings.OrderSaveFailed, ex); }
    }
}
