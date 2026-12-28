using System;
using System.Collections.Generic;

namespace VdeStress.Common
{
    public struct LivePoint
    {
        public double T;      // elapsed seconds at the start of the bucket
        public double Min;
        public double Max;
        public double Last;
        public double Aux;    // second series (working set), last value in the bucket
    }

    /// <summary>
    /// Live chart buffer that always covers the WHOLE run in bounded memory. When full, neighbouring buckets are merged
    /// and keep their min and max, so an 8-hour run still shows its first hour and never loses a spike.
    /// </summary>
    public sealed class LiveSeries
    {
        private readonly int _capacity;
        private readonly List<LivePoint> _points = new List<LivePoint>();
        private int _samplesPerBucket = 1;
        private int _inLastBucket;

        public LiveSeries(int capacity = 1200)
        {
            _capacity = Math.Max(4, capacity);
        }

        public IReadOnlyList<LivePoint> Points => _points;
        public double LastTime { get; private set; } = double.NegativeInfinity;

        public void Clear()
        {
            _points.Clear();
            _samplesPerBucket = 1;
            _inLastBucket = 0;
            LastTime = double.NegativeInfinity;
        }

        public bool Add(double t, double value, double aux)
        {
            if (t <= LastTime) return false;
            LastTime = t;

            if (_points.Count > 0 && _inLastBucket < _samplesPerBucket)
            {
                var p = _points[_points.Count - 1];
                p.Min = Math.Min(p.Min, value);
                p.Max = Math.Max(p.Max, value);
                p.Last = value;
                p.Aux = aux;
                _points[_points.Count - 1] = p;
                _inLastBucket++;
                return true;
            }

            if (_points.Count >= _capacity) MergePairs();
            _points.Add(new LivePoint { T = t, Min = value, Max = value, Last = value, Aux = aux });
            _inLastBucket = 1;
            return true;
        }

        private void MergePairs()
        {
            int w = 0;
            for (int i = 0; i < _points.Count; i += 2)
            {
                var a = _points[i];
                if (i + 1 < _points.Count)
                {
                    var b = _points[i + 1];
                    a.Min = Math.Min(a.Min, b.Min);
                    a.Max = Math.Max(a.Max, b.Max);
                    a.Last = b.Last;
                    a.Aux = b.Aux;
                }
                _points[w++] = a;
            }
            _points.RemoveRange(w, _points.Count - w);
            _samplesPerBucket *= 2;
        }
    }
}
