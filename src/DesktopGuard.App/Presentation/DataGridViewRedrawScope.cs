using System.Runtime.InteropServices;

namespace DesktopGuard.App.Presentation;

internal sealed class DataGridViewRedrawScope : IDisposable
{
    private const uint SetRedrawMessage = 0x000B;
    private readonly DataGridView? _grid;
    private readonly nint _handle;

    public DataGridViewRedrawScope(DataGridView grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        if (!grid.Visible || !grid.IsHandleCreated)
        {
            return;
        }

        _grid = grid;
        _handle = grid.Handle;
        SendMessage(_handle, SetRedrawMessage, 0, 0);
    }

    public void Dispose()
    {
        DataGridView? grid = _grid;
        if (grid is null || grid.IsDisposed || !grid.IsHandleCreated || grid.Handle != _handle)
        {
            return;
        }

        SendMessage(_handle, SetRedrawMessage, 1, 0);
        grid.Invalidate(invalidateChildren: true);
        grid.Update();
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
    private static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);
}
