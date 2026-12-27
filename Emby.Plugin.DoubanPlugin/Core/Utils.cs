using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Emby.Plugin.DoubanPlugin.Core
{
    public static class Utils
    {
        public static DateTime UnixTimeStampToDateTime(long unixTimeStamp)
        {
            // Unix timestamp is seconds past epoch
            DateTime dateTime = new DateTime(1970, 1, 1, 0, 0, 0, 0, DateTimeKind.Utc);
            dateTime = dateTime.AddSeconds(unixTimeStamp).ToLocalTime();
            return dateTime;
        }

        /// <summary>
        /// 转换数字
        /// </summary>
        public static int? ChineseNumberToInt(string str)
        {
            if (string.IsNullOrEmpty(str)) return null;

            if (int.TryParse(str, out var directNumber))
            {
                return directNumber;
            }

            var chineseNumberMap = new Dictionary<char, int>
            {
                { '零', 0 },
                { '一', 1 },
                { '二', 2 },
                { '两', 2 },
                { '三', 3 },
                { '四', 4 },
                { '五', 5 },
                { '六', 6 },
                { '七', 7 },
                { '八', 8 },
                { '九', 9 },
            };

            var total = 0;
            var current = 0;
            foreach (var ch in str)
            {
                if (chineseNumberMap.TryGetValue(ch, out var digit))
                {
                    current = digit;
                    continue;
                }

                var unit = ch switch
                {
                    '十' => 10,
                    '百' => 100,
                    '千' => 1000,
                    _ => 0,
                };

                if (unit == 0)
                {
                    return null;
                }

                total += (current == 0 ? 1 : current) * unit;
                current = 0;
            }

            return total + current;
        }

        /// <summary>
        /// 转换中文数字
        /// </summary>
        public static string? ToChineseNumber(int? number)
        {
            if (number is null || number < 0) return null;
            if (number == 0) return "零";

            const string digits = "零一二三四五六七八九";
            var units = new[] { string.Empty, "十", "百", "千" };
            var value = number.Value;
            var parts = new List<string>();
            var unitPosition = 0;
            var zeroPending = false;

            while (value > 0)
            {
                var digit = value % 10;
                if (digit == 0)
                {
                    if (!zeroPending && parts.Count > 0)
                    {
                        zeroPending = true;
                    }
                }
                else
                {
                    if (zeroPending)
                    {
                        parts.Insert(0, "零");
                        zeroPending = false;
                    }

                    var digitText = unitPosition == 1 && digit == 1 && value < 10
                        ? string.Empty
                        : digits[digit].ToString();
                    parts.Insert(0, digitText + units[Math.Min(unitPosition, units.Length - 1)]);
                }

                value /= 10;
                unitPosition++;
            }

            return string.Concat(parts);
        }
    }
}
