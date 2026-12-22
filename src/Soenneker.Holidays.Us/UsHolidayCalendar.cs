using System;
using System.Buffers;
using System.Collections.Generic;

namespace Soenneker.Holidays.Us;

/// <summary>A calculated calendar and any selected rules whose dates could not be calculated.</summary>
/// <remarks>An empty unresolved list means the selected catalog rules were resolved, not that every possible
/// proclamation, local holiday, or legal restriction has been discovered.</remarks>
public sealed class UsHolidayCalendar
{
    /// <summary>The calendar year.</summary>
    public int Year { get; }
    /// <summary>Chronologically ordered occurrences, retaining different holidays on the same day.</summary>
    public IReadOnlyList<UsHolidayOccurrence> Occurrences { get; }
    /// <summary>Rules needing externally supplied dates or outside their supported calculation range.</summary>
    public IReadOnlyList<UsHolidayDefinition> UnresolvedHolidays { get; }

    internal UsHolidayCalendar(int year, List<UsHolidayOccurrence> occurrences, List<UsHolidayDefinition> unresolved)
    {
        Year = year;
        const int insertionSortLimit = 6;
        if (occurrences.Count is > 1 and <= insertionSortLimit)
            SortSmallCalendar(occurrences);
        else if (occurrences.Count > insertionSortLimit && !IsStrictlyOrdered(occurrences))
            SortLargeCalendar(occurrences);

        Occurrences = occurrences.AsReadOnly();
        UnresolvedHolidays = unresolved.AsReadOnly();
    }

    // Weekly rules emit sorted dates. Equal dates still need ID ordering and deduplication.
    private static bool IsStrictlyOrdered(List<UsHolidayOccurrence> occurrences)
    {
        for (int i = 1; i < occurrences.Count; i++)
        {
            if (occurrences[i - 1].Date >= occurrences[i].Date)
                return false;
        }

        return true;
    }

    private static void SortLargeCalendar(List<UsHolidayOccurrence> occurrences)
    {
        // DateOnly uses 22 bits. The remaining 10 bits in the high word hold the catalog ID.
        // Sort the original index last to retain input order for matching dates and IDs.
        ulong[]? rented = null;
        Span<ulong> keys = occurrences.Count <= 256 ? stackalloc ulong[occurrences.Count] :
            (rented = ArrayPool<ulong>.Shared.Rent(occurrences.Count)).AsSpan(0, occurrences.Count);
        UsHolidayOccurrence[]? copy = null;
        try
        {
            bool sorted = true;
            ulong previous = 0;
            for (int i = 0; i < keys.Length; i++)
            {
                UsHolidayOccurrence item = occurrences[i];
                if ((uint)item.Id >= 1024)
                {
                    SortSmallCalendar(occurrences);
                    return;
                }
                ulong key = ((ulong)item.Date.DayNumber << 42) | ((ulong)item.Id << 32) | (uint)i;
                sorted &= key >= previous;
                keys[i] = previous = key;
            }

            if (!sorted)
            {
                keys.Sort();
                copy = ArrayPool<UsHolidayOccurrence>.Shared.Rent(occurrences.Count);
                occurrences.CopyTo(copy);
            }

            CompactCalendar(occurrences, keys, copy);
        }
        finally
        {
            if (copy != null)
                ArrayPool<UsHolidayOccurrence>.Shared.Return(copy, clearArray: true);
            if (rented != null)
                ArrayPool<ulong>.Shared.Return(rented);
        }
    }

    private static void CompactCalendar(List<UsHolidayOccurrence> occurrences, ReadOnlySpan<ulong> keys, UsHolidayOccurrence[]? copy)
    {
        int count = 0;
        HashSet<UsHolidayOccurrence>? seen = null;
        for (int start = 0; start < keys.Length;)
        {
            int end = start + 1;
            while (end < keys.Length && (keys[end] >> 32) == (keys[start] >> 32))
                end++;

            // Only occurrences with the same date and ID can be duplicates.
            int first = count;
            bool useSet = end - start > 8 && keys.Length > 32;
            if (useSet)
            {
                seen ??= new HashSet<UsHolidayOccurrence>();
                seen.Clear();
            }
            for (int i = start; i < end; i++)
            {
                UsHolidayOccurrence item = copy == null ? occurrences[i] : copy[unchecked((int)keys[i])];
                if (useSet ? !seen!.Add(item) : count > first && occurrences.IndexOf(item, first, count - first) >= 0)
                    continue;

                occurrences[count++] = item;
            }
            start = end;
        }
        occurrences.RemoveRange(count, occurrences.Count - count);
    }

    // The builder owns this list. Keep the first occurrence and preserve input order for equal dates and IDs.
    private static void SortSmallCalendar(List<UsHolidayOccurrence> occurrences)
    {
        int count = 0;
        for (int i = 0; i < occurrences.Count; i++)
        {
            UsHolidayOccurrence item = occurrences[i];
            if (occurrences.IndexOf(item, 0, count) >= 0)
                continue;

            int position = count;
            while (position > 0)
            {
                UsHolidayOccurrence previous = occurrences[position - 1];
                if (previous.Date < item.Date || (previous.Date == item.Date && previous.Id <= item.Id))
                    break;

                occurrences[position--] = previous;
            }

            occurrences[position] = item;
            count++;
        }

        occurrences.RemoveRange(count, occurrences.Count - count);
    }

    /// <summary>Checks whether any selected holiday covers part of a local date.</summary>
    /// <exception cref="InvalidOperationException">No matching occurrence exists but selected dates are unresolved.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The date is outside this calendar's year.</exception>
    public bool IsHoliday(DateOnly date)
    {
        ValidateYear(date);
        int index = FirstOnOrAfter(date);
        if (index < Occurrences.Count && Occurrences[index].Date == date)
            return true;
        EnsureResolved();
        return false;
    }

    /// <summary>Checks a local date and time, respecting partial-day boundaries.</summary>
    /// <exception cref="InvalidOperationException">No matching occurrence exists but selected dates are unresolved.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The date is outside this calendar's year.</exception>
    public bool IsHoliday(DateOnly date, TimeOnly time)
    {
        ValidateYear(date);
        for (int i = FirstOnOrAfter(date); i < Occurrences.Count && Occurrences[i].Date == date; i++)
        {
            if (Occurrences[i].Contains(time))
                return true;
        }
        EnsureResolved();
        return false;
    }

    private int FirstOnOrAfter(DateOnly date)
    {
        int low = 0;
        int high = Occurrences.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (Occurrences[mid].Date < date)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    private void ValidateYear(DateOnly date)
    {
        if (date.Year != Year)
            throw new ArgumentOutOfRangeException(nameof(date), "The date must be in the calendar's year.");
    }

    private void EnsureResolved()
    {
        if (UnresolvedHolidays.Count != 0)
            ThrowUnresolved();
    }

    internal static void ThrowUnresolved() =>
        throw new InvalidOperationException("Selected holiday dates are unresolved. Supply their dates before treating an unmatched date as a non-holiday.");
}
