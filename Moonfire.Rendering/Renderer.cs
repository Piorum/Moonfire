using System.Runtime.InteropServices;
using Moonfire.Ansi;
using Moonfire.Glyph;
using Moonfire.Logging;
using Moonfire.Rendering.Models;

namespace Moonfire.Rendering;

public class Renderer
{
    private static readonly TerminalWriter writer = new();

    private readonly RenderQueue renderQueue;
    private readonly DoubleBuffer buffer;
    
    private readonly ResizeHelper resizeHelper;

    private readonly RootView _rootView;
    private readonly TimeSpan _batchTimeout;

    public Renderer(RootView rootView, TimeSpan? batchTimeout = null)
    {
        _rootView = rootView;
        _batchTimeout = batchTimeout ?? TimeSpan.FromMicroseconds(100);

        resizeHelper = new(this);
        renderQueue = new(_batchTimeout);
        buffer = DoubleBuffer.New(_rootView.SizeX, _rootView.SizeY);
    }

    public void EnqueueAction(Action action) =>
        renderQueue.EnqueueAction(action);
    public void EnqueueActionClear(int x, int y, int w, int h) =>
        renderQueue.EnqueueActionClear(x, y, w, h);
    public void EnqueueActionPostRender(Action action) =>
        renderQueue.EnqueueActionPostRender(action);

    public void Run(CancellationToken token)
    {
        AnsiStringBuilder asb = new();
        RenderState rs = new();

        if(!resizeHelper.Registered)
            resizeHelper.RegisterResizeEvent();

        asb.EnterAlternateScreen().HideCursor().ClearScreen();
        writer.Write(asb);

        try
        {
            
            EnqueueAction(_rootView.Invalidate);

            while(!token.IsCancellationRequested)
            {
                var shouldRender = renderQueue.WaitAndRun(token);

                Logger.Debug(nameof(Rendering), $"[Starting New Render Cycle]");
                var renderStartTime = DateTime.Now;
                
                if(shouldRender)
                    Render(asb, rs);

                renderQueue.RunPostRenderTasks();

                Logger.Debug(nameof(Rendering), $" - (Total:    {(DateTime.Now - renderStartTime).TotalMicroseconds}us)");
            }
        }
        catch (OperationCanceledException) {} //Expected
        finally
        {
            asb.Clear();
            asb.ExitAlternateScreen().ShowCursor();
            writer.Write(asb);
        }
    }

    private void Render(AnsiStringBuilder asb, RenderState rs)
    {
        //Rearrange, returns true if something was changed
        if (!_rootView.Arrange())
            return;

        //Draw to back buffer
        _rootView.Draw(new TerminalContext(buffer.BackBuffer));

        //Excute manual clear tasks
        renderQueue.RunClearTasks(buffer.FrontBuffer);

        //Clear builder, reset state
        asb.Clear();
        rs.Reset();

        var frontBuffer = buffer.FrontBuffer.AsSpan();
        var backBuffer = buffer.BackBuffer.AsSpan();
        var width = _rootView.SizeX;

        for (int y = 0; y < _rootView.SizeY; y++)
        {
            var offset = y * width;
            var frontRow = frontBuffer.Slice(offset, width);
            var backRow = backBuffer.Slice(offset, width);

            if (MemoryMarshal.Cast<TerminalCell, ulong>(frontRow).SequenceEqual(MemoryMarshal.Cast<TerminalCell, ulong>(backRow)))
                continue;

            int x = 0;
            while(x < width)
            {
                var cell = backRow[x];
                
                if(cell == frontRow[x])
                {
                    if(rs.OutputIndex != 0)
                        rs.FlushToAsb(asb);

                    x += cell.Width;
                    continue;
                }

                if(cell.StyleId != rs.CurrentStyleId && rs.OutputIndex != 0)
                    rs.FlushToAsb(asb);

                if(rs.OutputIndex == 0)
                {
                    rs.CurrentStyleId = cell.StyleId;
                    rs.CurrentStyle = AnsiStyleFactory.Get(rs.CurrentStyleId);
                    rs.OutputStart = (x,y);
                }

                var glyph = GlyphFactory.Get(cell.GlyphId);
                x += glyph.VisualWidth;

                //Fallback to space if 2 wide glyph will be out of bounds.
                if(x > width)
                {
                    rs.OutputBuffer[rs.OutputIndex++] = (byte)' ';
                    rs.CursorMovement++;
                    continue;
                }

                var bytes = glyph.GraphemeCluster.AsSpan();
                bytes.CopyTo(rs.OutputBuffer.AsSpan(rs.OutputIndex));

                rs.OutputIndex += bytes.Length;
                rs.CursorMovement += glyph.VisualWidth;

                //Add extra space to "Fake" 2 wide characters
                if(glyph.VisualWidth > 1 && glyph.RealWidth < glyph.VisualWidth)
                    rs.OutputBuffer[rs.OutputIndex++] = (byte)' ';
            }
            if(rs.OutputIndex != 0)
                rs.FlushToAsb(asb);
        }
        //Append final escape codes like resetting properties
        asb.ResetProperties();

        writer.Write(asb);

        //Copies back buffer to front buffer
        buffer.UpdateFrontBuffer();
    }

    internal void Resize() =>
        resizeHelper.Resize(_rootView, buffer, renderQueue, writer);

}
