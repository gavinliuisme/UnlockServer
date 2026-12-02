using System;
using System.Collections.Generic;

namespace UnlockServer
{
    /// <summary>
    /// 最近一秒的原始 RSSI。解锁读取的是这段时间的平均值。
    /// </summary>
    public sealed class RssiWindow
    {
        public static readonly TimeSpan Span = TimeSpan.FromSeconds(1);
        private readonly List<Sample> _samples = new List<Sample>();
        private readonly object _gate = new object();

        public void Add(short rssi, DateTime now)
        {
            lock (_gate)
            {
                _samples.Add(new Sample(now, rssi));
                Trim(now);
            }
        }

        public bool TryGetAverage(DateTime now, out short average)
        {
            lock (_gate)
            {
                Trim(now);
                if (_samples.Count == 0)
                {
                    average = 0;
                    return false;
                }

                var sum = 0;
                foreach (var sample in _samples)
                    sum += sample.Rssi;
                average = (short)Math.Round(sum / (double)_samples.Count, MidpointRounding.AwayFromZero);
                return true;
            }
        }

        private void Trim(DateTime now)
        {
            var cutoff = now - Span;
            _samples.RemoveAll(sample => sample.At < cutoff);
        }

        private struct Sample
        {
            public Sample(DateTime at, short rssi)
            {
                At = at;
                Rssi = rssi;
            }

            public DateTime At;
            public short Rssi;
        }
    }
}
