using Xunit;

namespace Synthetic.Tests;

public class CalculatorTests
{
    [Fact]
    public void Adds() => Assert.Equal(5, Calculator.Add(2, 3));

    // Intentional failure: checks that a failed test becomes a readable annotation.
    [Fact]
    public void Intentional_failure_for_the_runner_check() => Assert.Equal(6, Calculator.Add(2, 3));
}
