public sealed class Bag<T>(T value)
{
    public T Value { get; set; } = value;
}

public static class BagExtensions
{
    extension<T>(Bag<T> bag)
    {
        public T this[T key]
        {
            get => bag.Value;
            set => bag.Value = value;
        }
    }
}

public sealed class Ordinary
{
    public int this[int key] => key;
}

public static class Uses
{
    public static int ReadExtension(Bag<int> bag, int key) => bag[key];
    public static void WriteExtension(Bag<int> bag, int key, int value) => bag[key] = value;
    public static int ReadOrdinary(Ordinary ordinary, int key) => ordinary[key];
    public static int ReadArray(int[] array, int key) => array[key];
    public static int ReadUnresolved(Bag<int> bag) => bag[true];
}
