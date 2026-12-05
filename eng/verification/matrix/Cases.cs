namespace MatrixFixture;

public sealed record Ok(int Value);
public sealed record Error(string Message);
public union Result(Ok, Error);
