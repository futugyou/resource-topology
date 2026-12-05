namespace Courtyard.Services.Route53;

public class Route53Pagination
{

    public record Page<T>(List<T> Items, string NextMarker, T? NextItem)
    {
        public bool IsTruncated()
        {
            return NextMarker != null;
        }
    }

    public static Page<T> Pages<T>(List<T> sortedItems, string marker, int pageSize, Func<T, string> id)
    {
        ArgumentNullException.ThrowIfNull(sortedItems);
        ArgumentNullException.ThrowIfNull(id);

        if (pageSize <= 0 || sortedItems.Count == 0)
        {
            return new Page<T>([], "", default);
        }

        int start = 0;
        if (!string.IsNullOrEmpty(marker))
        {
            bool found = false;
            for (int i = 0; i < sortedItems.Count; i++)
            {
                if (id(sortedItems[i]) == marker)
                {
                    start = i;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                return new Page<T>([], "", default);
            }
        }

        int remaining = sortedItems.Count - start;
        if (pageSize <= 0 || remaining <= pageSize)
        {
            return new Page<T>(sortedItems.GetRange(start, remaining), "", default);
        }
        int end = start + pageSize;
        T nextItem = sortedItems[end];
        return new Page<T>(sortedItems.GetRange(start, remaining), id(nextItem), nextItem);
    }
}