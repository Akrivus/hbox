public static class LiveReactionStorage
{
    public static void Write(string path, object value) => AtomicJsonFile.Write(path, value);
}
