using System;
using System.Collections.Generic;

namespace AiUsage
{
    internal sealed class ProviderResult
    {
        public string Id;
        public string Status;
        public string Detail;
        public DateTime UpdatedUtc;
        public List<Meter> Meters = new List<Meter>();
        public bool Success;
    }

    internal sealed class Meter
    {
        public string Label;
        public string Value;
        public double? Remaining;
        public DateTime? ResetUtc;
    }

    internal sealed class HistoryResult
    {
        public List<Usage> Rows = new List<Usage>();
        public Dictionary<string, string> Notes = new Dictionary<string, string>();
    }

    internal sealed class Usage
    {
        public string Id;
        public string Model;
        public DateTime Day;
        public long Input;
        public long Output;
        public long CacheRead;
        public long CacheWrite;
        public double? Cost;
    }
}
