namespace Everywhere.Extensions;

/// <summary>
/// Provides extension methods for <see cref="IList"/>.
/// </summary>
public static class ListExtensions
{
    extension<TList>(TList list) where TList : IList
    {
        /// <summary>
        /// Safely inserts an item at the specified index in the list if the index is valid.
        /// </summary>
        /// <param name="index"></param>
        /// <param name="item"></param>
        public void SafeInsert(int index, object? item)
        {
            if (index >= 0 && index <= list.Count)
            {
                list.Insert(index, item);
            }
        }
        
        /// <summary>
        /// Safely removes an item at the specified index from the list if the index is valid.
        /// </summary>
        /// <param name="index"></param>
        public void SafeRemoveAt(int index)
        {
            if (index >= 0 && index < list.Count)
            {
                list.RemoveAt(index);
            }
        }
    }
}