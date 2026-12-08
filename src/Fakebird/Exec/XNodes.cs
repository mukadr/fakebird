using System.Runtime.CompilerServices;
using Fakebird.Engine;
using Fakebird.Types;

namespace Fakebird.Exec;

/// <summary>Compiled expression.</summary>
public abstract class XNode
{
    public SqlType Type = SqlType.Null;
    /// <summary>Describe info: default column name, source relation/field.</summary>
    public string Name = "";
    public string? Relation;
    public string? Field;
    public bool NotNull;
    /// <summary>
    /// The type the engine evaluates with, when it differs from the described <see cref="Type"/>: DSQL describes
    /// scaled literals as BIGINT but sends those that fit in 32 bits as blr_long, so arithmetic on them is
    /// planned again by the engine (JRD) with INTEGER operands.
    /// </summary>
    public SqlType? EngineType;
    public SqlType EvalType => EngineType ?? Type;

    public abstract Value Eval(Ctx c);

    /// <summary>True when the node never depends on rows, params or state (can be folded).</summary>
    public virtual bool IsConstant => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool? EvalBool(Ctx c)
    {
        var v = Eval(c);
        if (v.IsNull) return null;
        if (v.Tag == VTag.Bool) return v.L != 0;
        return Conv.Cast(v, SqlType.Boolean).L != 0;
    }

    /// <summary>WHERE semantics: NULL/unknown is false.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsTrue(Ctx c)
    {
        var v = Eval(c);
        return v.Tag == VTag.Bool ? v.L != 0 : !v.IsNull && Conv.Cast(v, SqlType.Boolean).L != 0;
    }
}

public sealed class ConstNode : XNode
{
    public readonly Value Value;
    /// <summary>
    /// The value DSQL's describe sees for a literal (makePad/makeSubstr use literal lengths). A negated literal
    /// keeps its positive literal's descriptor, so it sees the positive value (Firebird quirk); folded
    /// expressions are not literals (null).
    /// </summary>
    public Value? Literal;
    public ConstNode(Value v, SqlType t)
    {
        Value = v;
        Type = t;
        Name = "CONSTANT";
        NotNull = !v.IsNull;
    }
    public override Value Eval(Ctx c) => Value;
    public override bool IsConstant => true;
}

/// <summary>Reads column <see cref="Index"/> of the current row of stream <see cref="Stream"/>.</summary>
public sealed class ColNode : XNode
{
    public readonly int Stream;
    public readonly int Index;
    public ColNode(int stream, int index, SqlType type)
    {
        Stream = stream;
        Index = index;
        Type = type;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override Value Eval(Ctx c) => c.Rows[Stream][Index];
}

public sealed class ParamNode : XNode
{
    public readonly int Index;
    public ParamNode(int index, SqlType type)
    {
        Index = index;
        Type = type;
        Name = "";
    }
    public override Value Eval(Ctx c) => c.Params[Index];
}

public enum ArithOp { Add, Sub, Mul, Div, Concat }

public sealed class ArithNode(ArithOp op, XNode l, XNode r) : XNode
{
    public readonly ArithOp Op = op;
    public readonly XNode L = l, R = r;

    public override Value Eval(Ctx c)
    {
        var a = L.Eval(c);
        if (a.IsNull) return a;
        var b = R.Eval(c);
        return Op == ArithOp.Concat ? ConcatTyped(a, b) : Arith.Eval(Op, EvalType, a, b);
    }

    Value ConcatTyped(in Value a, in Value b)
    {
        // an OCTETS (or binary blob) result concatenates bytes
        if (Type.IsBinary && !(a.IsNull || b.IsNull))
        {
            var x = a.Tag == VTag.Bytes ? a.AsBytes : Conv.Utf8.GetBytes(Conv.ToStr(a));
            var y = b.Tag == VTag.Bytes ? b.AsBytes : Conv.Utf8.GetBytes(Conv.ToStr(b));
            return Value.Bytes([.. x, .. y]);
        }
        var r = Arith.Concat(a, b);
        if (!r.IsNull && Type.IsString && r.Tag == VTag.String && Conv.CharLength(r.AsString) > 32765)
            throw Err.StringTruncation(32765, Conv.CharLength(r.AsString));
        return r;
    }

    public override bool IsConstant => L.IsConstant && R.IsConstant;
}

public sealed class NegNode(XNode x) : XNode
{
    public readonly XNode X = x;
    public override Value Eval(Ctx c) => Arith.Neg(X.Eval(c));
    public override bool IsConstant => X.IsConstant;
}

public enum CmpOp { Eq, Ne, Lt, Le, Gt, Ge }

public sealed class CmpNode : XNode
{
    public readonly CmpOp Op;
    public readonly XNode L, R;
    public readonly Collation Collation;

    public CmpNode(CmpOp op, XNode l, XNode r, Collation collation)
    {
        Op = op;
        L = l;
        R = r;
        Collation = collation;
        Type = SqlType.Boolean;
    }

    public override Value Eval(Ctx c)
    {
        var a = L.Eval(c);
        if (a.IsNull) return Value.Null;
        var b = R.Eval(c);
        if (b.IsNull) return Value.Null;
        return Value.Bool(Test(Op, Conv.Compare(a, b, Collation)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Test(CmpOp op, int cmp) => op switch
    {
        CmpOp.Eq => cmp == 0,
        CmpOp.Ne => cmp != 0,
        CmpOp.Lt => cmp < 0,
        CmpOp.Le => cmp <= 0,
        CmpOp.Gt => cmp > 0,
        _ => cmp >= 0,
    };

    public override bool IsConstant => L.IsConstant && R.IsConstant;
}

public sealed class AndNode : XNode
{
    public readonly XNode L, R;
    public AndNode(XNode l, XNode r) { L = l; R = r; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var a = L.EvalBool(c);
        if (a == false) return Value.False;
        var b = R.EvalBool(c);
        if (b == false) return Value.False;
        if (a == null || b == null) return Value.Null;
        return Value.True;
    }
}

public sealed class OrNode : XNode
{
    public readonly XNode L, R;
    public OrNode(XNode l, XNode r) { L = l; R = r; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var a = L.EvalBool(c);
        if (a == true) return Value.True;
        var b = R.EvalBool(c);
        if (b == true) return Value.True;
        if (a == null || b == null) return Value.Null;
        return Value.False;
    }
}

public sealed class NotNode : XNode
{
    public readonly XNode X;
    public NotNode(XNode x) { X = x; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var a = X.EvalBool(c);
        return a == null ? Value.Null : Value.Bool(!a.Value);
    }
}

public sealed class IsNullNode : XNode
{
    public readonly XNode X;
    public readonly bool Not;
    public IsNullNode(XNode x, bool not) { X = x; Not = not; Type = SqlType.Boolean; }
    public override Value Eval(Ctx c) => Value.Bool(X.Eval(c).IsNull != Not);
}

public sealed class IsDistinctNode : XNode
{
    public readonly XNode L, R;
    public readonly bool Not;
    public readonly Collation Collation;
    public IsDistinctNode(XNode l, XNode r, bool not, Collation col) { L = l; R = r; Not = not; Collation = col; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var a = L.Eval(c);
        var b = R.Eval(c);
        bool distinct;
        if (a.IsNull || b.IsNull) distinct = a.IsNull != b.IsNull;
        else distinct = Conv.Compare(a, b, Collation) != 0;
        return Value.Bool(distinct != Not);
    }
}

public sealed class IsBoolNode : XNode
{
    public readonly XNode X;
    public readonly bool? Expected;
    public readonly bool Not;
    public IsBoolNode(XNode x, bool? expected, bool not) { X = x; Expected = expected; Not = not; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var v = X.EvalBool(c);
        return Value.Bool((v == Expected) != Not);
    }
}

public sealed class BetweenNode : XNode
{
    public readonly XNode X, Lo, Hi;
    public readonly bool Not;
    public readonly Collation Collation;
    public BetweenNode(XNode x, XNode lo, XNode hi, bool not, Collation col) { X = x; Lo = lo; Hi = hi; Not = not; Collation = col; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var v = X.Eval(c);
        if (v.IsNull) return Value.Null;
        var lo = Lo.Eval(c);
        var hi = Hi.Eval(c);
        bool? geLo = lo.IsNull ? null : Conv.Compare(v, lo, Collation) >= 0;
        bool? leHi = hi.IsNull ? null : Conv.Compare(v, hi, Collation) <= 0;
        bool? r = geLo == false || leHi == false ? false : geLo == null || leHi == null ? null : true;
        if (r == null) return Value.Null;
        return Value.Bool(r.Value != Not);
    }
}

public sealed class InListNode : XNode
{
    public readonly XNode X;
    public readonly XNode[] List;
    public readonly bool Not;
    public readonly Collation Collation;
    public InListNode(XNode x, XNode[] list, bool not, Collation col) { X = x; List = list; Not = not; Collation = col; Type = SqlType.Boolean; }

    public override Value Eval(Ctx c)
    {
        var v = X.Eval(c);
        if (v.IsNull) return Value.Null;
        var sawNull = false;
        foreach (var e in List)
        {
            var w = e.Eval(c);
            if (w.IsNull) { sawNull = true; continue; }
            if (Conv.Compare(v, w, Collation) == 0) return Value.Bool(!Not);
        }
        if (sawNull) return Value.Null;
        return Value.Bool(Not);
    }
}

public sealed class CaseNode : XNode
{
    /// <summary>Searched CASE: (condition, result) pairs.</summary>
    public readonly (XNode When, XNode Then)[] Whens;
    public readonly XNode? Else;
    public CaseNode((XNode, XNode)[] whens, XNode? els) { Whens = whens; Else = els; Name = "CASE"; }

    public override Value Eval(Ctx c)
    {
        foreach (var (w, t) in Whens)
            if (w.IsTrue(c)) return Coerce(t.Eval(c));
        return Else == null ? Value.Null : Coerce(Else.Eval(c));
    }

    Value Coerce(in Value v) => Coercion.ToType(v, Type);
}

/// <summary>Simple CASE / DECODE: compares operand with each value.</summary>
public sealed class SimpleCaseNode : XNode
{
    public readonly XNode Operand;
    public readonly (XNode Value, XNode Then)[] Whens;
    public readonly XNode? Else;
    public readonly Collation Collation;
    public SimpleCaseNode(XNode operand, (XNode, XNode)[] whens, XNode? els, Collation col, string name)
    {
        Operand = operand; Whens = whens; Else = els; Collation = col; Name = name;
    }

    public override Value Eval(Ctx c)
    {
        var v = Operand.Eval(c);
        if (!v.IsNull)
            foreach (var (w, t) in Whens)
            {
                var x = w.Eval(c);
                if (!x.IsNull && Conv.Compare(v, x, Collation) == 0) return Coercion.ToType(t.Eval(c), Type, padChar: false);
            }
        return Else == null ? Value.Null : Coercion.ToType(Else.Eval(c), Type, padChar: false);
    }
}

public sealed class CoalesceNode : XNode
{
    public readonly XNode[] Args;
    public CoalesceNode(XNode[] args) { Args = args; Name = "COALESCE"; }

    public override Value Eval(Ctx c)
    {
        foreach (var a in Args)
        {
            var v = a.Eval(c);
            if (!v.IsNull) return Coercion.ToType(v, Type);
        }
        return Value.Null;
    }
}

public sealed class CastNode : XNode
{
    public readonly XNode X;
    public CastNode(XNode x, SqlType t) { X = x; Type = t; Name = "CAST"; NotNull = x.NotNull; }
    public override Value Eval(Ctx c) => Conv.Cast(X.Eval(c), Type, X.Type);
    // a move between the WITH and WITHOUT TIME ZONE types, or from text (that may name a zone or say NOW), depends on
    // the session time zone and the clock
    public override bool IsConstant => X.IsConstant
        && !(Type.IsDateTime && (Type.IsTz || X.Type.IsTz || X.Type.IsTextual || X.Type.Kind == TypeKind.Null));
}

/// <summary>
/// Text moved into a narrower character set without a cast (a concatenation's result, a LIKE pattern): every
/// character must exist there.
/// </summary>
public sealed class TransliterateNode : XNode
{
    public readonly XNode X;
    readonly Charset _to;

    public TransliterateNode(XNode x, Charset to)
    {
        X = x;
        _to = to;
        Type = x.Type;
        Name = x.Name;
        Relation = x.Relation;
        Field = x.Field;
        NotNull = x.NotNull;
        EngineType = x.EngineType;
    }

    public override Value Eval(Ctx c)
    {
        var v = X.Eval(c);
        if (v.Tag == VTag.String) Charsets.Check(v.AsString, _to);
        return v;
    }
}

/// <summary>Built-in function implemented by a delegate receiving the unevaluated argument nodes.</summary>
public sealed class FuncNode : XNode
{
    public readonly Func<Ctx, XNode[], FuncNode, Value> Impl;
    public readonly XNode[] Args;
    public object? State;
    public readonly bool Deterministic;

    public FuncNode(string name, Func<Ctx, XNode[], FuncNode, Value> impl, XNode[] args, SqlType type, bool deterministic = true)
    {
        Name = name;
        Impl = impl;
        Args = args;
        Type = type;
        Deterministic = deterministic;
    }

    public override Value Eval(Ctx c) => Impl(c, Args, this);

    public override bool IsConstant
    {
        get
        {
            if (!Deterministic) return false;
            foreach (var a in Args) if (!a.IsConstant) return false;
            return true;
        }
    }
}

/// <summary>Evaluated once per request (e.g. CURRENT_TIMESTAMP) or per call (context variables).</summary>
public sealed class CtxFuncNode : XNode
{
    readonly Func<Ctx, Value> _impl;

    public CtxFuncNode(Func<Ctx, Value> impl, SqlType type, string name)
    {
        _impl = impl;
        Type = type;
        Name = name;
    }

    public override Value Eval(Ctx c) => _impl(c);
}

public static class Coercion
{
    /// <summary>
    /// Converts a value to the static type of an expression if the representation differs. A value of type CHAR(n)
    /// holds n characters, blank padded, like Firebird's (a UNION, CASE, COALESCE or IIF merging shorter strings);
    /// <paramref name="padChar"/> false keeps the value's own length (DECODE and simple CASE, which Firebird
    /// doesn't pad).
    /// </summary>
    public static Value ToType(in Value v, SqlType t, bool padChar = true)
    {
        if (v.IsNull) return v;
        switch (t.Kind)
        {
            case TypeKind.Char when padChar && t.Charset != Charset.Octets && v.Tag == VTag.String:
            {
                if (Charsets.IsNarrow(t.Charset)) Charsets.Check(v.AsString, t.Charset);
                var len = Conv.CharLength(v.AsString);
                return len < t.Length ? Value.Str(v.AsString + new string(' ', t.Length - len)) : v;
            }
            case TypeKind.SmallInt:
            case TypeKind.Integer:
            case TypeKind.BigInt:
                if (v.Tag == VTag.Int && v.Scale == t.Scale) return v;
                break;
            case TypeKind.Int128:
                if (v.Tag is VTag.Int or VTag.Int128 && v.Scale == t.Scale) return v;
                break;
            case TypeKind.Float:
            case TypeKind.Double:
                if (v.Tag == VTag.Double) return v;
                break;
            case TypeKind.Char:
            case TypeKind.VarChar:
                // text moved into a narrower character set is transliterated
                if (t.Charset == Charset.Octets ? v.Tag == VTag.Bytes : v.Tag == VTag.String)
                {
                    if (Charsets.IsNarrow(t.Charset)) Charsets.Check(v.AsString, t.Charset);
                    return v;
                }
                break;
            case TypeKind.Blob:
                if (t.SubType == 1 ? v.Tag == VTag.String && !Charsets.IsNarrow(t.Charset) : v.Tag == VTag.Bytes) return v;
                break;
            case TypeKind.Date: if (v.Tag == VTag.Date) return v; break;
            case TypeKind.Time: if (v.Tag == VTag.Time) return v; break;
            case TypeKind.Timestamp: if (v.Tag == VTag.Timestamp) return v; break;
            case TypeKind.TimestampTz: if (v.Tag == VTag.TimestampTz) return v; break;
            case TypeKind.TimeTz: if (v.Tag == VTag.TimeTz) return v; break;
            case TypeKind.Boolean: if (v.Tag == VTag.Bool) return v; break;
            case TypeKind.Null: return v;
        }
        return Conv.Cast(v, t.IsString ? t.WithLength(Math.Max(t.Length, 32765 / Math.Max(1, t.BytesPerChar))) : t);
    }
}

/// <summary>RDB$DB_KEY of the current row of a table stream: 8 bytes, ordered like insertion.</summary>
public sealed class DbKeyNode : XNode
{
    readonly int _stream;
    public DbKeyNode(int stream) { _stream = stream; Type = SqlType.Char(8, Charset.Octets); Name = "DB_KEY"; }
    public override Value Eval(Ctx c)
    {
        var slot = c.Slots[_stream];
        if (slot == null) return Value.Null;
        var bytes = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(bytes, slot.Key);
        return Value.Bytes(bytes);
    }
}

/// <summary>A COMPUTED BY column, evaluated from its row when read.</summary>
public sealed class ComputedColNode(XNode expr, int stream, int index) : XNode
{
    public readonly int Stream = stream;
    public readonly int Index = index;
    public override Value Eval(Ctx c) => c.Rows[Stream] == null ? Value.Null : expr.Eval(c);
}
