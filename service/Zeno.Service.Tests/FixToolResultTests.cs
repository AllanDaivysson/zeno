using Zeno.Service.Fix;
using Zeno.Service.Protocol;
using Zeno.Service.Util;

namespace Zeno.Service.Tests;

public class FixToolResultTests
{
    [Fact]
    public void Reparacao_com_codigo_zero_so_reporta_que_o_processo_terminou()
    {
        var result = FixTools.RepairResult("SFC", new Proc.Result(0, "verificação concluída", false));
        Assert.Contains("código 0", result);
    }

    [Fact]
    public void Codigo_nao_zero_nao_e_reportado_como_sucesso()
    {
        var ex = Assert.Throws<ServiceException>(() => FixTools.RepairResult("DISM", new Proc.Result(5, "erro parcial", false)));
        Assert.Equal("command_failed", ex.Code);
        Assert.Contains("não confirmou sucesso", ex.Message);
        Assert.Contains("erro parcial", ex.Message);
    }

    [Fact]
    public void Timeout_nao_e_reportado_como_conclusao()
    {
        var ex = Assert.Throws<ServiceException>(() => FixTools.RepairResult("DISM", new Proc.Result(-1, "etapa 30%", true)));
        Assert.Equal("timeout", ex.Code);
        Assert.Contains("alterações parciais", ex.Message);
        Assert.Contains("etapa 30%", ex.Message);
    }
}
