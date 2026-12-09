using System;
using System.Globalization;

namespace WinSpotlight.Providers
{
    /// <summary>Small recursive-descent calculator: + - * / ^ % ! ( ), sqrt, sin (degrees), log, ln, pi, e ...</summary>
    public sealed class ExprParser
    {
        readonly string s;
        int p;

        ExprParser(string s) { this.s = s; }

        public static bool TryEvaluate(string input, out double value)
        {
            value = 0;
            try
            {
                var ps = new ExprParser(input.Replace(',', '.').Replace("×", "*").Replace("÷", "/").Replace("**", "^"));
                var v = ps.Expr();
                ps.Ws();
                if (ps.p != ps.s.Length || double.IsNaN(v) || double.IsInfinity(v)) return false;
                value = v;
                return true;
            }
            catch { return false; }
        }

        void Ws() { while (p < s.Length && char.IsWhiteSpace(s[p])) p++; }
        bool Eat(char c) { Ws(); if (p < s.Length && s[p] == c) { p++; return true; } return false; }

        bool NextIsOperand(int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i < s.Length && (char.IsDigit(s[i]) || s[i] == '(' || s[i] == '.');
        }

        double Expr()
        {
            var v = Term();
            while (true)
            {
                if (Eat('+')) v += Term();
                else if (Eat('-')) v -= Term();
                else return v;
            }
        }

        double Term()
        {
            var v = Unary();
            while (true)
            {
                Ws();
                if (Eat('*')) v *= Unary();
                else if (Eat('/')) v /= Unary();
                else if (p < s.Length && (s[p] == 'x' || s[p] == 'X') && NextIsOperand(p + 1)) { p++; v *= Unary(); }
                else if (p < s.Length && (s[p] == '(' || char.IsLetter(s[p]))) v *= Unary(); // implicit: 2pi, 3(4+1)
                else return v;
            }
        }

        double Unary()
        {
            if (Eat('-')) return -Unary();
            if (Eat('+')) return Unary();
            return Power();
        }

        double Power()
        {
            var b = Postfix();
            if (Eat('^')) return Math.Pow(b, Unary());
            return b;
        }

        double Postfix()
        {
            var v = Primary();
            while (true)
            {
                if (Eat('%')) v /= 100;
                else if (Eat('!')) v = Fact(v);
                else return v;
            }
        }

        double Primary()
        {
            Ws();
            if (p >= s.Length) throw new FormatException();
            if (Eat('('))
            {
                var v = Expr();
                if (!Eat(')')) throw new FormatException();
                return v;
            }
            char c = s[p];
            if (char.IsDigit(c) || c == '.')
            {
                int st = p;
                while (p < s.Length && (char.IsDigit(s[p]) || s[p] == '.')) p++;
                if (p + 1 < s.Length && (s[p] == 'e' || s[p] == 'E') &&
                    (char.IsDigit(s[p + 1]) || ((s[p + 1] == '-' || s[p + 1] == '+') && p + 2 < s.Length && char.IsDigit(s[p + 2]))))
                {
                    p += 2;
                    while (p < s.Length && char.IsDigit(s[p])) p++;
                }
                return double.Parse(s.Substring(st, p - st), NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            if (char.IsLetter(c))
            {
                int st = p;
                while (p < s.Length && char.IsLetterOrDigit(s[p])) p++;
                var id = s.Substring(st, p - st).ToLowerInvariant();
                if (id == "pi") return Math.PI;
                if (id == "e") return Math.E;
                Func<double, double> f = id switch
                {
                    "sqrt" => Math.Sqrt,
                    "cbrt" => Math.Cbrt,
                    "sin" => x => Math.Sin(x * Math.PI / 180),
                    "cos" => x => Math.Cos(x * Math.PI / 180),
                    "tan" => x => Math.Tan(x * Math.PI / 180),
                    "asin" => x => Math.Asin(x) * 180 / Math.PI,
                    "acos" => x => Math.Acos(x) * 180 / Math.PI,
                    "atan" => x => Math.Atan(x) * 180 / Math.PI,
                    "log" => Math.Log10,
                    "log2" => Math.Log2,
                    "ln" => Math.Log,
                    "abs" => Math.Abs,
                    "round" => Math.Round,
                    "floor" => Math.Floor,
                    "ceil" => Math.Ceiling,
                    "exp" => Math.Exp,
                    _ => null
                };
                if (f == null) throw new FormatException();
                return f(Postfix());
            }
            throw new FormatException();
        }

        static double Fact(double v)
        {
            if (v < 0 || v > 170 || v != Math.Floor(v)) throw new FormatException();
            double r = 1;
            for (int i = 2; i <= (int)v; i++) r *= i;
            return r;
        }
    }
}
