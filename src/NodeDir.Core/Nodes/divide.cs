namespace NodeDir.Core;

internal static class DivideNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("divide", "Divide", "Divide two numbers",
        PortType.Number, (left, right) => (decimal)right == 0m ? throw new DivideByZeroException("Cannot divide by zero.") : (decimal)left / (decimal)right);
}
