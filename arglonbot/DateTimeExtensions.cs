namespace arglonbot
{
    public static class DateTimeExtensions
    {
        public static int YearsSince(this DateTime date, DateTime time)
        {
            var isTimeMonthAfterDateMonth = time.Month > date.Month;
            var isTimeMonthEqualToDateMonth = time.Month == date.Month;
            var isTimeDayAfterOrOnDateDay = time.Day >= date.Day;

            return (time.Year - date.Year - 1) + ((isTimeMonthAfterDateMonth || (isTimeMonthEqualToDateMonth && isTimeDayAfterOrOnDateDay)) ? 1 : 0);
        }

        public static int MonthsSince(this DateTime date, DateTime time)
        {
            return ((time.Year - date.Year) * 12)
                + (time.Month - date.Month);
        }
    }

    public enum WeekdayOccurrence
    {
        First,
        Second,
        Third,
        Fourth,
        Last
    }
}
