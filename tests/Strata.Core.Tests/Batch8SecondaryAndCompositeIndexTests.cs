using System;
using Strata.Core.Engine;
using Strata.Core.Index;
using Xunit;

namespace Strata.Core.Tests;

public sealed class Batch8SecondaryAndCompositeIndexTests
{
    [Fact]
    public void SecondaryStringIndex_DeveSuportarBuscaExataPorPrefixoERemocao()
    {
        SecondaryStringIndex idx = new("idx_clientes_nome", "clientes", "nome");
        idx.Add("Ana Maria", new RecordPointer(1, 0));
        idx.Add("Ana Paula", new RecordPointer(1, 1));
        idx.Add("Ana Paula", new RecordPointer(1, 1)); // idempotente para o mesmo ponteiro
        idx.Add("Bruno Silva", new RecordPointer(1, 2));
        idx.Add("Carlos", new RecordPointer(2, 0));

        Assert.Equal(4, idx.DistinctKeyCount);
        Assert.Equal(2, idx.FindByPrefix("Ana").Count);
        Assert.Single(idx.FindExact("Ana Paula"));

        Assert.True(idx.Remove("Ana Paula", new RecordPointer(1, 1)));
        Assert.Empty(idx.FindExact("Ana Paula"));
        Assert.Equal(3, idx.DistinctKeyCount);

        idx.Clear();
        Assert.Equal(0, idx.TotalEntryCount);
    }

    [Fact]
    public void CompositeKeyEncoder_DevePreservarOrdemLexicograficaDeIntRealBoolETexto()
    {
        byte[] negKey = CompositeKeyEncoder.Encode(new[]
        {
            DbValue.FromInt(-500),
            DbValue.FromText("alpha")
        });
        byte[] zeroKey = CompositeKeyEncoder.Encode(new[]
        {
            DbValue.FromInt(0),
            DbValue.FromText("alpha")
        });
        byte[] posKey = CompositeKeyEncoder.Encode(new[]
        {
            DbValue.FromInt(42),
            DbValue.FromText("beta")
        });
        byte[] posEarlierText = CompositeKeyEncoder.Encode(new[]
        {
            DbValue.FromInt(42),
            DbValue.FromText("alfa")
        });

        Assert.True(CompositeKeyEncoder.CompareEncoded(negKey, zeroKey) < 0);
        Assert.True(CompositeKeyEncoder.CompareEncoded(zeroKey, posKey) < 0);
        Assert.True(CompositeKeyEncoder.CompareEncoded(posEarlierText, posKey) < 0);

        byte[] nullFirst = CompositeKeyEncoder.Encode(new[] { DbValue.Null(Strata.Core.Catalog.ColumnType.Int) });
        byte[] nonNull = CompositeKeyEncoder.Encode(new[] { DbValue.FromInt(-999999) });
        Assert.True(CompositeKeyEncoder.CompareEncoded(nullFirst, nonNull) < 0);

        byte[] negReal = CompositeKeyEncoder.Encode(new[] { DbValue.FromReal(-12.5) });
        byte[] posReal = CompositeKeyEncoder.Encode(new[] { DbValue.FromReal(3.14) });
        Assert.True(CompositeKeyEncoder.CompareEncoded(negReal, posReal) < 0);

        byte[] falseVal = CompositeKeyEncoder.Encode(new[] { DbValue.FromBool(false) });
        byte[] trueVal = CompositeKeyEncoder.Encode(new[] { DbValue.FromBool(true) });
        Assert.True(CompositeKeyEncoder.CompareEncoded(falseVal, trueVal) < 0);
    }

    [Fact]
    public void CompositeKeyEncoder_DeveEvitarColisaoDeNulByteEmStrings()
    {
        byte[] a = CompositeKeyEncoder.Encode(new[]
        {
            DbValue.FromText("ab"),
            DbValue.FromText("c")
        });
        byte[] b = CompositeKeyEncoder.Encode(new[]
        {
            DbValue.FromText("a"),
            DbValue.FromText("bc")
        });

        Assert.NotEqual(0, CompositeKeyEncoder.CompareEncoded(a, b));

        var rangeRes = new SecondaryStringIndex("idx_range", "t", "c");
        rangeRes.Add("alpha", new RecordPointer(1, 0));
        rangeRes.Add("beta", new RecordPointer(1, 1));
        rangeRes.Add("gamma", new RecordPointer(1, 2));
        Assert.Equal(2, rangeRes.FindRange("alpha", "beta").Count);

        var bounds = CompositeKeyEncoder.EncodePrefixBounds(new[] { DbValue.FromInt(10) });
        byte[] mid = CompositeKeyEncoder.Encode(new[] { DbValue.FromInt(10), DbValue.FromText("x") });
        Assert.True(CompositeKeyEncoder.CompareEncoded(bounds.LowerBound, mid) < 0);
        Assert.True(CompositeKeyEncoder.CompareEncoded(mid, bounds.UpperBound) < 0);

        Assert.True(CompositeKeyEncoder.CompareComponentsDirectly(
            new[] { DbValue.FromInt(1) },
            new[] { DbValue.FromInt(2) }) < 0);
        Assert.NotEmpty(CompositeKeyEncoder.ToHexPreview(mid));

        Assert.Empty(rangeRes.FindRange("zzz", "aaa"));
        Assert.Single(rangeRes.FindRange("beta", "beta"));
        Assert.True(rangeRes.Remove("alpha", new RecordPointer(1, 0)));
        Assert.False(rangeRes.Remove("inexistente", new RecordPointer(1, 0)));
        Assert.Equal(2, rangeRes.TotalEntryCount);

        byte[] emptyComposite = CompositeKeyEncoder.Encode(Array.Empty<DbValue>());
        Assert.Empty(emptyComposite);

        Assert.Equal("idx_range", rangeRes.IndexName);
        Assert.Equal("t", rangeRes.TableName);
        Assert.Equal("c", rangeRes.ColumnName);
        rangeRes.Clear();
        Assert.Equal(0, rangeRes.TotalEntryCount);
    }
}
