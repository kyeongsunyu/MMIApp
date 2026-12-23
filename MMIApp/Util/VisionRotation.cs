using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MMI
{
    // The angle between the camera's sensor columns and the direction the
    // stage moves, measured from one scan of a target with straight vertical
    // and horizontal edges (a USAF chart).
    //
    // In a TDI scan that angle is what blurs: each line is the sum of N rows
    // that saw the object N times, sliding sideways by tan(angle) pixels a
    // row, so the edges spread by N * tan(angle) pixels across the scan.
    //
    // Two slopes in the image give it, whatever the target's own angle:
    //   a vertical edge, row after row, drifts by tan(target vs motion)
    //   a horizontal edge, across the columns, rises by tan(target vs sensor)
    // so their sum is the sensor against the motion. The target does not have
    // to be lined up first.
    //
    // Signs follow the image: x to the right, y down the scan. Which way to
    // turn the camera for a smaller number is found by turning it once.
    public static class VisionRotation
    {
        public class Result
        {
            public bool Ok;
            public double SensorVsMotionDeg;   // the TDI blur angle
            public double TargetVsMotionDeg;   // the vertical edges against the scan
            public double SpreadDeg;           // how well the edges agree (MAD of the sum's parts)
            public int VerticalEdges, HorizontalEdges;
        }

        // Half the window either side of an edge, and the band an edge is followed over.
        private const int Half = 60;
        private const int Band = 400;
        private const int Sub = 16;
        // Bands are taken every BandStep pixels; enough of them, not all.
        private const int BandStep = 1200;
        private const int MinEdges = 5;

        // The turned bands, kept for the next scan: 7 MB each, one for every
        // thread at work. New ones for each band were 100 MB a scan, and up to
        // 0.9 GB of them lay about before the collector came round.
        private static readonly ConcurrentBag<byte[]> bands = new ConcurrentBag<byte[]>();

        public static Result Measure(byte[] px, int w, int h)
        {
            Result r = new Result();
            if (px == null || w < 4 * Half || h < Band || px.Length < (long)w * h) return r;

            // vertical edges: bands of rows, the edge followed down the band
            List<double> v = new List<double>();
            object lk = new object();
            int nRowBands = Math.Max(1, (h - Band) / BandStep + 1);
            Parallel.For(0, nRowBands, i =>
            {
                List<double> s = Slopes(px, w, i * BandStep, Band);
                lock (lk) v.AddRange(s);
            });

            // horizontal edges: bands of columns, copied turned on their side
            // so that the same edge follower runs along them
            List<double> hz = new List<double>();
            int nColBands = Math.Max(1, (w - Band) / BandStep + 1);
            Parallel.For(0, nColBands, i =>
            {
                int x0 = i * BandStep;
                byte[] t;
                if (!bands.TryTake(out t) || t.Length != Band * h) t = new byte[Band * h];
                for (int y = 0; y < h; y++)
                {
                    long src = (long)y * w + x0;
                    for (int j = 0; j < Band; j++) t[(long)j * h + y] = px[src + j];
                }
                List<double> s = Slopes(t, h, 0, Band);
                bands.Add(t);
                lock (lk) hz.AddRange(s);
            });

            r.VerticalEdges = v.Count;
            r.HorizontalEdges = hz.Count;
            if (v.Count < MinEdges || hz.Count < MinEdges) return r;

            double sv = Median(v), sh = Median(hz);
            double av = Math.Atan(sv), ah = Math.Atan(sh);
            r.TargetVsMotionDeg = av * 180.0 / Math.PI;
            r.SensorVsMotionDeg = (av + ah) * 180.0 / Math.PI;
            r.SpreadDeg = Math.Sqrt(Sq(Mad(v, sv) / Math.Sqrt(v.Count)) + Sq(Mad(hz, sh) / Math.Sqrt(hz.Count))) * 180.0 / Math.PI;
            r.Ok = true;
            return r;
        }

        // One edge followed down a band: its centre, its dx/dy and the rows it
        // was followed over. VisionFocus measures the edge's width along it.
        internal class EdgeLine
        {
            public double X, Y, Slope;
            public int Y0, Rows;
        }

        // The clean vertical edges in bands of Band rows taken every step rows.
        internal static List<EdgeLine> VerticalEdges(byte[] px, int w, int h, int step)
        {
            List<EdgeLine> v = new List<EdgeLine>();
            if (px == null || w < 4 * Half || h < Band || px.Length < (long)w * h) return v;
            object lk = new object();
            int n = Math.Max(1, (h - Band) / step + 1);
            Parallel.For(0, n, i =>
            {
                List<EdgeLine> s = Edges(px, w, i * step, Band);
                lock (lk) v.AddRange(s);
            });
            return v;
        }

        private static List<double> Slopes(byte[] d, int w, int y0, int bh)
        {
            List<double> o = new List<double>();
            foreach (EdgeLine e in Edges(d, w, y0, bh)) o.Add(e.Slope);
            return o;
        }

        private static double Sq(double x) { return x * x; }

        private static double Median(List<double> a)
        {
            double[] s = a.ToArray();
            Array.Sort(s);
            int n = s.Length;
            return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
        }

        private static double Mad(List<double> a, double m)
        {
            List<double> d = new List<double>(a.Count);
            foreach (double x in a) d.Add(Math.Abs(x - m));
            return 1.4826 * Median(d);
        }

        private static double[] Row(byte[] d, int w, int y0, int n, int a, int b)
        {
            double[] p = new double[b - a + 1];
            for (int y = y0; y < y0 + n; y++)
            {
                long r = (long)y * w;
                for (int x = a; x <= b; x++) p[x - a] += d[r + x];
            }
            for (int k = 0; k < p.Length; k++) p[k] /= n;
            return p;
        }

        private static double Cross(double[] p, double t, bool up)
        {
            for (int x = 0; x < p.Length - 1; x++)
                if (up ? (p[x] < t && p[x + 1] >= t) : (p[x] > t && p[x + 1] <= t))
                    return x + (t - p[x]) / (p[x + 1] - p[x]);
            return double.NaN;
        }

        // Every clean edge in the band: flat, unsaturated levels either side
        // and no neighbour within Half pixels, each followed down the band.
        private static List<EdgeLine> Edges(byte[] d, int w, int y0, int bh)
        {
            List<EdgeLine> o = new List<EdgeLine>();
            double[] p = Row(d, w, y0 + bh / 2 - 8, 16, 0, w - 1);
            for (int x = Half + 20; x < w - Half - 20; x++)
            {
                if (Math.Abs(p[x + Half / 2] - p[x - Half / 2]) < 15) continue;
                double L = 0, R = 0;
                for (int k = 0; k < 15; k++) { L += p[x - Half + k] / 15; R += p[x + Half - k] / 15; }
                double dd = R - L;
                if (Math.Abs(dd) < 15 || Math.Max(L, R) > 245) continue;
                double m = (L + R) / 2;
                if ((p[x] < m) == (p[x + 1] < m)) continue;
                double va = 0, vb = 0;
                for (int k = 0; k < 15; k++)
                {
                    va = Math.Max(va, Math.Abs(p[x - Half + k] - L));
                    vb = Math.Max(vb, Math.Abs(p[x + Half - k] - R));
                }
                if (va > 0.06 * Math.Abs(dd) + 1 || vb > 0.06 * Math.Abs(dd) + 1) continue;

                EdgeLine e;
                if (Follow(d, w, x, y0, bh, out e)) o.Add(e);
                x += Half;
            }
            return o;
        }

        // The edge's centre in each Sub rows of the band, from the middle
        // outward, and the straight line through them.
        private static bool Follow(byte[] d, int w, int xc, int y0, int bh, out EdgeLine line)
        {
            line = null;
            double slope;
            int nb = bh / Sub;
            List<double> ys = new List<double>(), xs = new List<double>();
            foreach (int dir in new[] { 1, -1 })
            {
                double c = xc, pv = double.NaN;
                for (int i = dir > 0 ? nb / 2 : nb / 2 - 1; i >= 0 && i < nb; i += dir)
                {
                    int a = (int)c - Half, b = (int)c + Half;
                    if (a < 0 || b >= w) return false;
                    double[] p = Row(d, w, y0 + i * Sub, Sub, a, b);
                    double L = 0, R = 0;
                    for (int k = 0; k < 12; k++) { L += p[k] / 12; R += p[p.Length - 1 - k] / 12; }
                    if (Math.Abs(R - L) < 12) return false;
                    double e = Cross(p, (L + R) / 2, R > L);
                    if (double.IsNaN(e)) return false;
                    e += a;
                    if (!double.IsNaN(pv) && Math.Abs(e - pv) > 8) return false;
                    ys.Add(y0 + i * Sub + (Sub - 1) / 2.0);
                    xs.Add(e);
                    c = double.IsNaN(pv) ? e : e + (e - pv) * 0.7;
                    pv = e;
                }
            }
            double my = 0, mx = 0;
            for (int k = 0; k < ys.Count; k++) { my += ys[k]; mx += xs[k]; }
            my /= ys.Count; mx /= ys.Count;
            double sxy = 0, syy = 0;
            for (int k = 0; k < ys.Count; k++) { sxy += (ys[k] - my) * (xs[k] - mx); syy += (ys[k] - my) * (ys[k] - my); }
            slope = sxy / syy;
            double rr = 0;
            for (int k = 0; k < ys.Count; k++) { double q = xs[k] - mx - slope * (ys[k] - my); rr += q * q; }
            if (Math.Sqrt(rr / ys.Count) > 1.2) return false;
            line = new EdgeLine { X = mx, Y = my, Slope = slope, Y0 = y0, Rows = bh };
            return true;
        }
    }
}
