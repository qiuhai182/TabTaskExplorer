using System;
using System.Globalization;
using System.Text;

namespace TabTaskExplorer.Kernel.Services;

/// <summary>
/// 命令面板专用安全算术表达式求值器：手写递归下降，只允许数字、小数点、空白、
/// 圆括号、一元正负号和 + - * / %。不使用 DataTable、动态编译、脚本或反射。
/// 语法：expression = term {(+|-) term}；term = unary {(*|/|%) unary}；
/// unary = (+|-) unary | primary；primary = number | '(' expression ')'。
/// </summary>
public static class CommandExpressionEvaluator
{
    /// <summary>表达式最大字符数（按 UTF-16 字符计）。</summary>
    public const int MaxLength = 256;

    /// <summary>括号最大嵌套深度。</summary>
    public const int MaxNestingDepth = 32;

    /// <summary>计算并返回中文错误；成功时 error 为 null，value 为有限数值。</summary>
    /// <param name="expression">算术表达式。</param>
    /// <param name="value">计算结果；失败为 0。</param>
    /// <param name="error">失败原因；成功为 null。</param>
    /// <returns>失败返回中文错误，成功返回 null。</returns>
    public static string? TryEvaluate(string? expression, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(expression))
        {
            return "请输入要计算的表达式";
        }

        if (expression.Length > MaxLength)
        {
            return "表达式过长：最多允许 " + MaxLength + " 个字符";
        }

        // 先做独立的字符白名单检查，确保任何字母、函数名、分号或脚本标记都不会进入解析器。
        foreach (char c in expression)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (!(char.IsDigit(c) || c == '.' || c == '+' || c == '-'
                || c == '*' || c == '/' || c == '%' || c == '(' || c == ')'))
            {
                return "表达式包含不允许的字符：" + DescribeIllegalCharacter(c)
                    + "；仅支持数字、小数、括号和 + - * / %";
            }
        }

        int depth = 0;
        foreach (char c in expression)
        {
            if (c == '(')
            {
                depth++;
                if (depth > MaxNestingDepth)
                {
                    return "括号嵌套过深：最多允许 " + MaxNestingDepth + " 层";
                }
            }
            else if (c == ')')
            {
                depth--;
                if (depth < 0)
                {
                    return "括号不匹配：存在多余的右括号";
                }
            }
        }

        if (depth != 0)
        {
            return "括号不匹配：缺少右括号";
        }

        Parser parser = new Parser(expression);
        double result;
        try
        {
            result = parser.Parse();
        }
        catch (ExpressionException error)
        {
            return error.Message;
        }

        if (double.IsNaN(result))
        {
            return "计算结果不是有效数字";
        }

        if (double.IsInfinity(result))
        {
            return "计算结果超出可表示范围";
        }

        value = result;
        return null;
    }

    /// <summary>便捷求值；非法表达式返回 null，适合测试与调用方分支。</summary>
    public static double? EvaluateOrNull(string? expression)
    {
        string? error = TryEvaluate(expression, out double value);
        return error == null ? value : null;
    }

    /// <summary>把结果格式化为最多 12 位小数的固定区域文本，避免科学计数法影响复制。</summary>
    public static string FormatResult(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return value.ToString("G17", CultureInfo.InvariantCulture);
        }

        if (value == 0)
        {
            value = 0; // 消除 -0。
        }

        // G15 可消除常见浮点尾数，同时不会把很小的非零结果直接四舍五入成 0；必要时使用科学计数法。
        return value.ToString("G15", CultureInfo.InvariantCulture);
    }

    /// <summary>非法字符只显示安全的可见表示，避免把整段敏感输入写入错误状态或日志。</summary>
    private static string DescribeIllegalCharacter(char c)
    {
        if (char.IsControl(c))
        {
            return "控制字符 U+" + ((int)c).ToString("X4", CultureInfo.InvariantCulture);
        }

        return "“" + c.ToString() + "”";
    }

    private sealed class Parser
    {
        private readonly string text;
        private int position;

        public Parser(string text)
        {
            this.text = text;
        }

        public double Parse()
        {
            this.SkipWhiteSpace();
            if (this.position >= this.text.Length)
            {
                throw new ExpressionException("表达式为空，请输入数字和运算符");
            }

            double result = this.ParseAdditive();
            this.SkipWhiteSpace();
            if (this.position < this.text.Length)
            {
                throw this.Error("运算符或括号位置不正确");
            }

            return result;
        }

        private double ParseAdditive()
        {
            double left = this.ParseMultiplicative();
            while (true)
            {
                this.SkipWhiteSpace();
                if (!this.TryConsume('+') && !this.TryConsume('-'))
                {
                    return left;
                }

                char op = this.text[this.position - 1];
                double right = this.ParseMultiplicative();
                left = op == '+' ? left + right : left - right;
                this.EnsureFinite(left);
            }
        }

        private double ParseMultiplicative()
        {
            double left = this.ParseUnary();
            while (true)
            {
                this.SkipWhiteSpace();
                if (!this.TryConsume('*') && !this.TryConsume('/') && !this.TryConsume('%'))
                {
                    return left;
                }

                char op = this.text[this.position - 1];
                double right = this.ParseUnary();
                if ((op == '/' || op == '%') && right == 0)
                {
                    throw new ExpressionException(op == '/' ? "除数不能为零" : "取模运算的除数不能为零");
                }

                left = op == '*' ? left * right : op == '/' ? left / right : left % right;
                this.EnsureFinite(left);
            }
        }

        private double ParseUnary()
        {
            this.SkipWhiteSpace();
            if (this.TryConsume('+'))
            {
                return this.ParseUnary();
            }

            if (this.TryConsume('-'))
            {
                double value = this.ParseUnary();
                this.EnsureFinite(value);
                return -value;
            }

            return this.ParsePrimary();
        }

        private double ParsePrimary()
        {
            this.SkipWhiteSpace();
            if (this.position >= this.text.Length)
            {
                throw this.Error("表达式不完整，缺少数字或右操作数");
            }

            if (this.TryConsume('('))
            {
                double nested = this.ParseAdditive();
                this.SkipWhiteSpace();
                if (!this.TryConsume(')'))
                {
                    throw this.Error("括号不匹配：缺少右括号");
                }

                return nested;
            }

            if (this.position >= this.text.Length)
            {
                throw this.Error("表达式不完整，缺少数字");
            }

            char start = this.text[this.position];
            if (!char.IsDigit(start) && start != '.')
            {
                throw this.Error("此处应为数字或左括号");
            }

            int numberStart = this.position;
            bool hasDigit = false;
            bool hasDot = false;
            while (this.position < this.text.Length)
            {
                char c = this.text[this.position];
                if (char.IsDigit(c))
                {
                    hasDigit = true;
                    this.position++;
                }
                else if (c == '.' && !hasDot)
                {
                    hasDot = true;
                    this.position++;
                }
                else
                {
                    break;
                }
            }

            if (!hasDigit)
            {
                throw this.Error("小数格式不正确：小数点前后至少需要一位数字");
            }

            if (this.position < this.text.Length && this.text[this.position] == '.')
            {
                throw this.Error("数字格式不正确：一个小数只能包含一个小数点");
            }

            string numberText = this.text.Substring(numberStart, this.position - numberStart);
            if (!double.TryParse(numberText, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double number))
            {
                throw this.Error("数字格式不正确");
            }

            this.EnsureFinite(number);
            return number;
        }

        private void EnsureFinite(double value)
        {
            if (double.IsNaN(value))
            {
                throw new ExpressionException("计算结果不是有效数字");
            }

            if (double.IsInfinity(value))
            {
                throw new ExpressionException("计算结果超出可表示范围");
            }
        }

        private bool TryConsume(char expected)
        {
            if (this.position < this.text.Length && this.text[this.position] == expected)
            {
                this.position++;
                return true;
            }

            return false;
        }

        private void SkipWhiteSpace()
        {
            while (this.position < this.text.Length && char.IsWhiteSpace(this.text[this.position]))
            {
                this.position++;
            }
        }

        private ExpressionException Error(string message)
        {
            return new ExpressionException(message + "（位置 " + (this.position + 1) + "）");
        }
    }

    private sealed class ExpressionException : Exception
    {
        public ExpressionException(string message) : base(message)
        {
        }
    }
}
