using Luban.DataVisitors;
using Luban.Types;
using Luban.Utils;

namespace Luban.Datas;

public class DDateTime : DType
{
    public DateTime Time { get; }

    public override string TypeName => "datetime";

    public DDateTime(DateTime time)
    {

        this.Time = time;
    }

    public override bool Equals(object obj)
    {
        return obj is DDateTime d && Time == d.Time;
    }

    public override int GetHashCode()
    {
        return Time.GetHashCode();
    }

    public override int CompareTo(DType other)
    {
        if (other is DDateTime d)
        {
            return this.Time.CompareTo(d.Time);
        }
        throw new System.NotSupportedException();
    }

    public string ToFormatString()
    {
        return DataUtil.FormatDateTime(Time);
    }

    public long GetUnixTime(TimeZoneInfo asTimeZone)
    {
        // Excel 读出的 DateTime 一般为 Unspecified，表示配置时区墙钟时间。
        // 直接 ConvertTime 会吃进各 OS 对 1970 年前历史时区的差异
        // （例如 macOS Asia/Shanghai 在 1901 前为 LMT +08:05，Windows China Standard Time 固定 +08:00），
        // 导致同一份表跨平台导出的 datetime unix 秒不一致。对早期日期改用近代同月日探测偏移。
        var local = DateTime.SpecifyKind(Time, DateTimeKind.Unspecified);
        var offset = GetStableUtcOffset(asTimeZone, local);
        return new DateTimeOffset(local, offset).ToUnixTimeSeconds();
    }

    private static TimeSpan GetStableUtcOffset(TimeZoneInfo timeZone, DateTime localUnspecified)
    {
        DateTime probe = localUnspecified;
        if (localUnspecified.Year < 1970)
        {
            int day = Math.Min(localUnspecified.Day, DateTime.DaysInMonth(2000, localUnspecified.Month));
            probe = new DateTime(2000, localUnspecified.Month, day,
                localUnspecified.Hour, localUnspecified.Minute, localUnspecified.Second,
                localUnspecified.Millisecond, DateTimeKind.Unspecified);
        }
        return timeZone.GetUtcOffset(probe);
    }

    public override void Apply<T>(IDataActionVisitor<T> visitor, T x)
    {
        visitor.Accept(this, x);
    }

    public override void Apply<T1, T2>(IDataActionVisitor<T1, T2> visitor, T1 x, T2 y)
    {
        visitor.Accept(this, x, y);
    }

    public override void Apply<T>(IDataActionVisitor2<T> visitor, TType type, T x)
    {
        visitor.Accept(this, type, x);
    }

    public override void Apply<T1, T2>(IDataActionVisitor2<T1, T2> visitor, TType type, T1 x, T2 y)
    {
        visitor.Accept(this, type, x, y);
    }

    public override TR Apply<TR>(IDataFuncVisitor<TR> visitor)
    {
        return visitor.Accept(this);
    }

    public override TR Apply<T, TR>(IDataFuncVisitor<T, TR> visitor, T x)
    {
        return visitor.Accept(this, x);
    }

    public override TR Apply<T1, T2, TR>(IDataFuncVisitor<T1, T2, TR> visitor, T1 x, T2 y)
    {
        return visitor.Accept(this, x, y);
    }

    public override TR Apply<TR>(IDataFuncVisitor2<TR> visitor, TType type)
    {
        return visitor.Accept(this, type);
    }

    public override TR Apply<T, TR>(IDataFuncVisitor2<T, TR> visitor, TType type, T x)
    {
        return visitor.Accept(this, type, x);
    }

    public override TR Apply<T1, T2, TR>(IDataFuncVisitor2<T1, T2, TR> visitor, TType type, T1 x, T2 y)
    {
        return visitor.Accept(this, type, x, y);
    }
}
