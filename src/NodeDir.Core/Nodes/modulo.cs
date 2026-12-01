namespace NodeDir.Core;

internal static class ModuloNode
{
    public static NodeDefinition Definition { get; } = ValueOperation.Binary("modulo", "Modulo", "Return the remainder after division (sign follows the left operand)",
        PortType.Number, (left, right) => (decimal)right == 0m ? throw new DivideByZeroException("Cannot divide by zero.") : (decimal)left % (decimal)right);
}