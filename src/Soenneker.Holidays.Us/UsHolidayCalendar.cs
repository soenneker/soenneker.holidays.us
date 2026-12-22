using System;
using System.Collections.Generic;
using System.Linq;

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
        if (occurrences.Count is > 1 and <= 32)
            SortSmallCalendar(occurrences);

        Occurrences = occurrences.Count <= 32 || IsStrictlyOrdered(occurrences)
            ? occurrences.AsReadOnly()
            : Array.AsReadOnly(occurrences.Distinct().OrderBy(h => h.Date).ThenBy(h => h.Id).ToArray());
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
