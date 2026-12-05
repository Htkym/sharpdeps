using System;
using System.Text.Json;
using SharpDeps.Query.Tests;

Console.WriteLine(JsonSerializer.Serialize(ExplorationTests.MeasureCollectionReplay(args[0], args[1])));
