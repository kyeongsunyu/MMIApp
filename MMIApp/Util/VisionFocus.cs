using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MMI
{
    // Where across the sensor the scan is in focus, from one scan of a target
    // with straight vertical edges (a USAF chart): for levelling the camera
    // or the target until the whole width is sharp.
    //
    // Each vertical edge's width (10-90 %, across the edge) is measured along
    // its length. Out of focus by z, an edge widens as w = sqrt(w0^2 + d^2)
    // with d in proportion to |z|, so the widths give |z| over the image.
    // They are fitted with
    //   z = a + b*u + c*v + q*u^2      u = x across, v = y down the scan, both -1..+1
    // b is the tilt across the sensor, q the bow (field curvature or a bent
    // target), c the tilt along the scan. Widths do not say on which side of
    // focus a point is, so z changes sign on a line found by trying them all.
    //
    // What the operator turns by: the column in focus (best in the middle,
    // 8192 of 16384) and the widths at the two ends (best equal). Which way
    // the focus plane leans is not in one image; one more scan with Z moved
    // tells it.
    public static class VisionFocus
    {
        public class Result
        {
            public bool Ok;
            public int Edges, Cells;
            public double BestX;               // column in focus at mid-scan; NaN if outside the image
            public double BestXStart, BestXEnd; // the same at the scan's start and end
            public double WidthLeft, WidthCentre, WidthRight; // fitted edge width at mid-scan, px
            public double MinWidth;            // the sharpest cells' width, px
            public double Tilt, Bow, ScanTilt; // b, q, c above, in px of blur
            public double Rms;                 // fit error, px
            public string Profile = "";        // measured width per 1024 columns, for the log
        }

        private const int Step = 400;     // a band of edges every Step rows
        private const int CellW = 1024;   // cells for the medians: columns
        private const int CellRows = 4;   // and parts of the scan
        private const int MinPerCell = 3;
        private const double W0Max = 3.0; // an edge's width in focus, px (lens and pixel)

        public static Result Measure(byte[] px, int w, int h)
        {
            Result r = new Result();
            List<VisionRotation.EdgeLine> lines = VisionRotation.VerticalEdges(px, w, h, Step);

            double[] width = new double[lines.Count];
            Parallel.For(0, lines.Count, i => { width[i] = Width(px, w, lines[i]); });

            // medians per cell
            int nx = (w + CellW - 1) / CellW;
            List<double>[,] cell = new List<double>[nx, CellRows];
            for (int i = 0; i < nx; i++) for (int j = 0; j < CellRows; j++) cell[i, j] = new List<double>();
            List<double>[] col = new List<double>[nx];
            for (int i = 0; i < nx; i++) col[i] = new List<double>();
            for (int k = 0; k < lines.Count; k++)
            {
                if (double.IsNaN(width[k]) || width[k] > 40) continue;
                r.Edges++;
                int i = Math.Min(nx - 1, Math.Max(0, (int)(lines[k].X / CellW)));
                int j = Math.Min(CellRows - 1, Math.Max(0, (int)(lines[k].Y * CellRows / h)));
                cell[i, j].Add(width[k]);
                col[i].Add(width[k]);
            }

            List<double> cx = new List<double>(), cy = new List<double>(), cw = new List<double>();
            for (int i = 0; i < nx; i++)
                for (int j = 0; j < CellRows; j++)
                {
                    if (cell[i, j].Count < MinPerCell) continue;
                    cx.Add(Math.Min(w, (i + 0.5) * CellW));
                    cy.Add((j + 0.5) * h / CellRows);
                    cw.Add(Median(cell[i, j]));
                }
            r.Cells = cw.Count;

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < nx; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(col[i].Count >= MinPerCell ? Median(col[i]).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "-");
            }
            r.Profile = sb.ToString();

            // enough of the width covered to say how it leans
            double xmin = double.MaxValue, xmax = double.MinValue;
            foreach (double x in cx) { xmin = Math.Min(xmin, x); xmax = Math.Max(xmax, x); }
            if (r.Cells < 6 || xmax - xmin < w / 2.0) return r;

            double minW = double.MaxValue;
            foreach (double x in cw) minW = Math.Min(minW, x);
            r.MinWidth = minW;
            double w0 = Math.Min(W0Max, minW);

            int n = cw.Count;
            double[] u = new double[n], v = new double[n], d = new double[n];
            double xc = w / 2.0, yc = h / 2.0;
            for (int k = 0; k < n; k++)
            {
                u[k] = (cx[k] - xc) / xc;
                v[k] = (cy[k] - yc) / yc;
                d[k] = Math.Sqrt(Math.Max(cw[k] * cw[k] - w0 * w0, 0));
            }

            // z changes sign on the line u = u1 + s*v; every line is tried
            double best = double.MaxValue;
            double[] bp = null;
            object lk = new object();
            Parallel.For(0, 161, iu =>
            {
                double u1 = -1.2 + iu * 0.015;
                for (int is_ = 0; is_ <= 60; is_++)
                {
                    double s = -0.6 + is_ * 0.02;
                    double[,] A = new double[4, 4];
                    double[] B = new double[4];
                    for (int k = 0; k < n; k++)
                    {
                        double sg = u[k] < u1 + s * v[k] ? -1 : 1;
                        double[] f = { 1, u[k], v[k], u[k] * u[k] };
                        for (int a = 0; a < 4; a++)
                        {
                            B[a] += f[a] * sg * d[k];
                            for (int b = 0; b < 4; b++) A[a, b] += f[a] * f[b];
                        }
                    }
                    double[] p = Solve(A, B);
                    if (p == null) continue;
                    double err = 0;
                    for (int k = 0; k < n; k++)
                    {
                        double e = Math.Abs(Z(p, u[k], v[k])) - d[k];
                        err += e * e;
                    }
                    lock (lk) if (err < best) { best = err; bp = p; }
                }
            });
            if (bp == null) return r;

            r.Rms = Math.Sqrt(best / n);
            r.Tilt = bp[1];
            r.ScanTilt = bp[2];
            r.Bow = bp[3];
            r.WidthLeft = Math.Sqrt(w0 * w0 + Sq(Z(bp, -1, 0)));
            r.WidthCentre = Math.Sqrt(w0 * w0 + Sq(Z(bp, 0, 0)));
            r.WidthRight = Math.Sqrt(w0 * w0 + Sq(Z(bp, 1, 0)));
            r.BestX = Root(bp, 0) * xc + xc;
            r.BestXStart = Root(bp, -1) * xc + xc;
            r.BestXEnd = Root(bp, 1) * xc + xc;
            r.Ok = true;
            return r;
        }

        private static double Z(double[] p, double u, double v) { return p[0] + p[1] * u + p[2] * v + p[3] * u * u; }

        // The column (as u) where z is nearest zero, inside the image; NaN when
        // the plane does not cross focus in it.
        private static double Root(double[] p, double v)
        {
            double bu = double.NaN, bz = double.MaxValue;
            for (int i = 0; i <= 2000; i++)
            {
                double u = -1 + i * 0.001;
                double z = Math.Abs(Z(p, u, v));
                if (z < bz) { bz = z; bu = u; }
            }
            // a minimum at the border without a crossing is not focus
            if ((bu <= -0.999 || bu >= 0.999) && bz > 1.0) return double.NaN;
            return bu;
        }

        // 10-90 % width across the edge, from the band's rows laid along the
        // edge's line at half-pixel steps.
        private static double Width(byte[] px, int w, VisionRotation.EdgeLine e)
        {
            const int hw = 55;
            int n = hw * 4;
            double[] s = new double[n];
            int[] ct = new int[n];
            for (int y = e.Y0; y < e.Y0 + e.Rows; y++)
            {
                double ec = e.X + e.Slope * (y - e.Y);
                long row = (long)y * w;
                for (int x = (int)(ec - hw) + 1; x < ec + hw; x++)
                {
                    if (x < 0 || x >= w) continue;
                    int bi = (int)((x - ec + hw) * 2);
                    if (bi >= 0 && bi < n) { s[bi] += px[row + x]; ct[bi]++; }
                }
            }
            for (int k = 0; k < n; k++) s[k] = ct[k] > 0 ? s[k] / ct[k] : (k > 0 ? s[k - 1] : 0);
            double va = 0, vb = 0;
            for (int k = 0; k < 20; k++) { va += s[2 + k] / 20; vb += s[n - 22 + k] / 20; }
            double dd = vb - va;
            if (Math.Abs(dd) < 12) return double.NaN;
            bool up = dd > 0;
            double c10 = Cross(s, va + 0.1 * dd, up), c90 = Cross(s, va + 0.9 * dd, up);
            return Math.Abs(c90 - c10) / 2;
        }

        private static double Cross(double[] p, double t, bool up)
        {
            for (int x = 0; x < p.Length - 1; x++)
                if (up ? (p[x] < t && p[x + 1] >= t) : (p[x] > t && p[x + 1] <= t))
                    return x + (t - p[x]) / (p[x + 1] - p[x]);
            return double.NaN;
        }

        private static double Sq(double x) { return x * x; }

        private static double Median(List<double> a)
        {
            double[] s = a.ToArray();
            Array.Sort(s);
            int n = s.Length;
            return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
        }

        private static double[] Solve(double[,] A, double[] B)
        {
            const int m = 4;
            double[,] M = new double[m, m + 1];
            for (int i = 0; i < m; i++) { for (int j = 0; j < m; j++) M[i, j] = A[i, j]; M[i, m] = B[i]; }
            for (int c = 0; c < m; c++)
            {
                int p = c;
                for (int r = c + 1; r < m; r++) if (Math.Abs(M[r, c]) > Math.Abs(M[p, c])) p = r;
                if (Math.Abs(M[p, c]) < 1e-12) return null;
                for (int j = 0; j <= m; j++) { double t = M[c, j]; M[c, j] = M[p, j]; M[p, j] = t; }
                for (int r = 0; r < m; r++)
                {
                    if (r == c) continue;
                    double f = M[r, c] / M[c, c];
                    for (int j = 0; j <= m; j++) M[r, j] -= f * M[c, j];
                }
            }
            double[] x = new double[m];
            for (int i = 0; i < m; i++) x[i] = M[i, m] / M[i, i];
            return x;
        }
    }
}
