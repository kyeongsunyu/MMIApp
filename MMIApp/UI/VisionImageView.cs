using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MMI
{
    // The image of Auto > VISION, ported from GrabDemo's CEGrabberDisplayWnd.
    //
    // Shows an 8 bit grey frame fitted to the control. The wheel zooms about
    // the cursor, dragging pans, a double click fits again. PixelChanged
    // reports the image position under the cursor and its grey level, or -1
    // when the cursor is off the image.
    //
    // The view is reduced here, into a bitmap the size of the control. GDI+
    // was given the whole image before: a second copy of it, and for every
    // paint a 32 bit one of the visible part - 1.2 GB for a fitted scan - and
    // the paint died of OutOfMemoryException once the PC had no more to give.
    public class VisionImageView : Control
    {
        private const float MaxZoom = 32f;

        private Bitmap screen;            // what is painted, the control's size
        private byte[] pixels = new byte[0];
        private int nWidth, nHeight;

        private bool bFit = true;
        private float fZoom = 1f;
        private PointF ptOrigin;          // control position of image pixel (0, 0)

        private bool bDragging;
        private Point ptDragStart;
        private PointF ptOriginAtDrag;

        public event EventHandler<VisionPixelEventArgs> PixelChanged;

        public VisionImageView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(0x12, 0x13, 0x16);
            ForeColor = Color.FromArgb(0x9A, 0xA0, 0xA6);
        }

        public int ImageWidth { get { return nWidth; } }
        public int ImageHeight { get { return nHeight; } }
        public bool HasImage { get { return nWidth > 0; } }
        public float Zoom { get { return fZoom; } }

        // A live frame is reduced from four lines a screen row at most (fast);
        // a still image from every pixel, which does not shimmer on fine
        // structure such as an MTF target.
        public bool Live { get; set; }

        // The current frame, packed 8 bit (pitch == width). Valid until the
        // next SetImage.
        public byte[] Pixels { get { return pixels; } }

        // Takes the frame; the array is kept (not copied) until the next call.
        public void SetImage(byte[] data, int w, int h)
        {
            if (data == null || w <= 0 || h <= 0 || data.Length < w * h) return;

            bool bResized = w != nWidth || h != nHeight;
            pixels = data;
            nWidth = w;
            nHeight = h;
            if (bResized) bFit = true;
            if (bFit) FitToWindow();
            Invalidate();
        }

        public void Clear()
        {
            pixels = new byte[0];
            nWidth = nHeight = 0;
            Invalidate();
        }

        // The frame as an 8 bit BMP.
        public void SaveBmp(string path)
        {
            if (!HasImage) return;
            int nStride = (nWidth + 3) / 4 * 4;
            const int nHeader = 14 + 40 + 256 * 4;
            long nSize = nHeader + (long)nStride * nHeight;
            if (nSize > uint.MaxValue) throw new IOException("The image is too large for a BMP file (4 GB).");

            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (BinaryWriter bw = new BinaryWriter(fs))
            {
                bw.Write((byte)'B'); bw.Write((byte)'M');
                bw.Write((uint)nSize); bw.Write(0); bw.Write(nHeader);
                bw.Write(40); bw.Write(nWidth); bw.Write(nHeight);
                bw.Write((short)1); bw.Write((short)8);
                bw.Write(0); bw.Write((uint)(nSize - nHeader));
                bw.Write(3780); bw.Write(3780);         // 96 dpi
                bw.Write(256); bw.Write(256);
                for (int i = 0; i < 256; i++) bw.Write(i * 0x010101);

                byte[] pad = new byte[nStride - nWidth];
                for (int y = nHeight - 1; y >= 0; y--)  // bottom line first
                {
                    bw.Write(pixels, y * nWidth, nWidth);
                    bw.Write(pad);
                }
            }
        }
        public void FitToWindow()
        {
            bFit = true;
            if (nWidth <= 0 || nHeight <= 0 || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            fZoom = Math.Min((float)ClientSize.Width / nWidth, (float)ClientSize.Height / nHeight);
            ptOrigin = new PointF((ClientSize.Width - nWidth * fZoom) / 2f, (ClientSize.Height - nHeight * fZoom) / 2f);
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (bFit) FitToWindow();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);

            if (!HasImage)
            {
                TextRenderer.DrawText(g, CLanguage.Text("No image"), Font, ClientRectangle, ForeColor,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            if (screen == null || screen.Width != w || screen.Height != h)
            {
                if (screen != null) screen.Dispose();
                screen = null;
                screen = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            }
            Render(screen);
            g.DrawImageUnscaled(screen, 0, 0);
        }

        // Where the screen pixels first..last of one axis take their value
        // from: image pixels from[i] to to[i]-1, the outer two only in part
        // (weights in 1/4096). Above 1:1 each takes the one pixel it lies on,
        // so an image pixel is a clean square.
        private const int One = 4096;

        private void Spans(int nScreen, float fOrigin, int nImage, out int first, out int last,
                           out int[] from, out int[] to, out int[] wFirst, out int[] wLast)
        {
            from = new int[nScreen]; to = new int[nScreen];
            wFirst = new int[nScreen]; wLast = new int[nScreen];
            first = nScreen; last = -1;
            for (int i = 0; i < nScreen; i++)
            {
                double a = ((double)i - fOrigin) / fZoom, b = ((double)i + 1 - fOrigin) / fZoom;
                if (fZoom >= 1f)
                {
                    a = Math.Floor((a + b) / 2);
                    b = a + 1;
                }
                a = Math.Max(a, 0);
                b = Math.Min(b, nImage);
                if (b - a < 1e-6) continue;

                int n0 = (int)Math.Floor(a), n1 = (int)Math.Ceiling(b);
                from[i] = n0;
                to[i] = n1;
                wFirst[i] = Math.Max(1, (int)Math.Round((Math.Min(b, n0 + 1) - a) * One));
                wLast[i] = n1 - n0 == 1 ? wFirst[i] : Math.Max(1, (int)Math.Round((b - (n1 - 1)) * One));
                if (first > i) first = i;
                last = i;
            }
        }

        // Each screen pixel is the mean of the image under it.
        private unsafe void Render(Bitmap target)
        {
            int w = target.Width, h = target.Height;
            int x0, x1, y0, y1;
            int[] xFrom, xTo, xwFirst, xwLast, yFrom, yTo, ywFirst, ywLast;
            Spans(w, ptOrigin.X, nWidth, out x0, out x1, out xFrom, out xTo, out xwFirst, out xwLast);
            Spans(h, ptOrigin.Y, nHeight, out y0, out y1, out yFrom, out yTo, out ywFirst, out ywLast);

            int nBack = BackColor.ToArgb();
            byte[] px = pixels;
            int nImageWidth = nWidth;
            bool bLive = Live;
            int nLeft = x1 >= x0 ? xFrom[x0] : 0, nRight = x1 >= x0 ? xTo[x1] : 0;

            BitmapData bd = target.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                IntPtr pScan0 = bd.Scan0;
                int nStride = bd.Stride;
                Parallel.For(0, h, () => new int[nRight - nLeft], (y, state, sum) =>
                {
                    int* pDst = (int*)((byte*)pScan0 + (long)y * nStride);
                    if (y < y0 || y > y1 || x1 < x0)
                    {
                        for (int x = 0; x < w; x++) pDst[x] = nBack;
                        return sum;
                    }

                    // the image lines of this row added up, then along the row
                    Array.Clear(sum, 0, sum.Length);
                    long nRowWeight = 0;
                    int nStep = bLive ? Math.Max(1, (yTo[y] - yFrom[y]) / 4) : 1;
                    fixed (byte* pSrc0 = px)
                    fixed (int* pSum = sum)
                    {
                        for (int sy = yFrom[y]; sy < yTo[y]; sy += nStep)
                        {
                            int wy = sy == yFrom[y] ? ywFirst[y] : sy == yTo[y] - 1 ? ywLast[y] : One;
                            nRowWeight += wy;
                            byte* pSrc = pSrc0 + (long)sy * nImageWidth + nLeft;
                            for (int i = 0; i < sum.Length; i++) pSum[i] += pSrc[i] * wy;
                        }

                        for (int x = 0; x < w; x++)
                        {
                            if (x < x0 || x > x1) { pDst[x] = nBack; continue; }
                            int a = xFrom[x] - nLeft, b = xTo[x] - nLeft;
                            long s = (long)pSum[a] * xwFirst[x], nWeight = xwFirst[x];
                            for (int i = a + 1; i < b - 1; i++) s += (long)pSum[i] * One;
                            if (b - a > 1)
                            {
                                s += (long)pSum[b - 1] * xwLast[x];
                                nWeight += xwLast[x] + (long)One * (b - a - 2);
                            }
                            nWeight *= nRowWeight;
                            int v = (int)((s + nWeight / 2) / nWeight);
                            pDst[x] = unchecked((int)0xFF000000) | v * 0x010101;
                        }
                    }
                    return sum;
                }, sum => { });
            }
            finally { target.UnlockBits(bd); }
        }
        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            if (!Focused && FindForm() != null && FindForm().ContainsFocus) Focus();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!HasImage) return;

            float fFit = Math.Min((float)ClientSize.Width / nWidth, (float)ClientSize.Height / nHeight);
            float fNew = fZoom * (e.Delta > 0 ? 1.25f : 0.8f);
            fNew = Math.Max(Math.Min(fFit, 1f) * 0.5f, Math.Min(MaxZoom, fNew));

            // keep the image point under the cursor where it is
            float ix = (e.X - ptOrigin.X) / fZoom, iy = (e.Y - ptOrigin.Y) / fZoom;
            fZoom = fNew;
            ptOrigin = new PointF(e.X - ix * fZoom, e.Y - iy * fZoom);
            bFit = false;
            Invalidate();
            ReportPixel(e.Location);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left && HasImage)
            {
                bDragging = true;
                ptDragStart = e.Location;
                ptOriginAtDrag = ptOrigin;
                Cursor = Cursors.SizeAll;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (bDragging)
            {
                ptOrigin = new PointF(ptOriginAtDrag.X + e.X - ptDragStart.X, ptOriginAtDrag.Y + e.Y - ptDragStart.Y);
                bFit = false;
                Invalidate();
            }
            ReportPixel(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bDragging = false;
            Cursor = Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            PixelChanged?.Invoke(this, new VisionPixelEventArgs(-1, -1, -1));
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);
            FitToWindow();
        }

        private void ReportPixel(Point p)
        {
            if (PixelChanged == null) return;
            int x = -1, y = -1, v = -1;
            if (HasImage)
            {
                int ix = (int)Math.Floor((p.X - ptOrigin.X) / fZoom);
                int iy = (int)Math.Floor((p.Y - ptOrigin.Y) / fZoom);
                if (ix >= 0 && iy >= 0 && ix < nWidth && iy < nHeight && pixels.Length >= nWidth * nHeight)
                {
                    x = ix; y = iy; v = pixels[iy * nWidth + ix];
                }
            }
            PixelChanged(this, new VisionPixelEventArgs(x, y, v));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && screen != null)
            {
                screen.Dispose();
                screen = null;
            }
            base.Dispose(disposing);
        }
    }

    public class VisionPixelEventArgs : EventArgs
    {
        public VisionPixelEventArgs(int x, int y, int value) { X = x; Y = y; Value = value; }
        public int X { get; private set; }
        public int Y { get; private set; }
        public int Value { get; private set; }
    }
}
