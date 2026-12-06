namespace SemanticNet11;

public static class Consumer
{
    public static string Read() =>
#if NET11_0
        Net11Api.Read();
#else
        Net10Api.Read();
#endif
}
