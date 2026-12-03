using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;

[assembly: CommandClass(typeof(COESG.RenumPvCommand))]

namespace COESG
{
    /// <summary>
    /// RENUMPV
    /// Renumera estruturas a partir da selecionada, no sentido jusante,
    /// preservando o prefixo do nome (PV, PVE ou TL) e trocando só o número.
    /// </summary>
    public class RenumPvCommand
    {
        // Aceita "PV - 12", "PVE-3", "TL -15" etc. O grupo "prefixo" guarda exatamente
        // o texto original antes do número (inclusive espaços e hífen), para ser reaproveitado.
        private static readonly Regex PadraoNome = new Regex(
            @"^(?<prefixo>\s*(?:PVE|PV|TL)\s*-\s*)(?<numero>\d+)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Ligação de um tubo com as duas estruturas das pontas
        private class LigacaoTubo
        {
            public ObjectId TuboId;
            public ObjectId Ini;   // StartStructureId
            public ObjectId Fim;   // EndStructureId
        }

        // Item que será renomeado
        private class ItemRenum
        {
            public ObjectId Id;
            public string NomeAntigo;
            public string NomeNovo;
        }

        [CommandMethod("RENUMPV")]
        public void RenumPV()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Database db = doc.Database;
            Editor ed = doc.Editor;

            // 1) Seleção da estrutura inicial (somente Structure é aceito)
            PromptEntityOptions peo = new PromptEntityOptions("\nSelecione a estrutura inicial: ");
            peo.SetRejectMessage("\nO objeto selecionado não é uma estrutura (Structure).");
            peo.AddAllowedClass(typeof(Structure), true);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;

            // 2) Número inicial (padrão 1; pode ser trocado)
            PromptIntegerOptions pio = new PromptIntegerOptions("\nInforme o número inicial");
            pio.AllowNegative = false;
            pio.AllowZero = false;
            pio.DefaultValue = 1;
            pio.UseDefaultValue = true;
            PromptIntegerResult pir = ed.GetInteger(pio);
            if (pir.Status != PromptStatus.OK) return;
            int numero = pir.Value;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                try
                {
                    // 3) Estrutura selecionada -> rede a que pertence (sem pedir a rede ao usuário)
                    Structure estSel = (Structure)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                    ObjectId redeId = estSel.NetworkId;

                    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc =
                        Autodesk.Civil.ApplicationServices.CivilApplication.ActiveDocument;
                    if (redeId.IsNull || !civilDoc.GetPipeNetworkIds().Contains(redeId))
                    {
                        ed.WriteMessage("\n[RENUMPV] A estrutura não pertence a uma rede de tubulação do desenho.");
                        return;
                    }

                    Network rede = (Network)tr.GetObject(redeId, OpenMode.ForRead);

                    // 4) Mapa: estrutura -> tubos ligados a ela
                    Dictionary<ObjectId, List<LigacaoTubo>> mapa = new Dictionary<ObjectId, List<LigacaoTubo>>();
                    foreach (ObjectId pid in rede.GetPipeIds())
                    {
                        Pipe p = (Pipe)tr.GetObject(pid, OpenMode.ForRead);
                        LigacaoTubo lig = new LigacaoTubo();
                        lig.TuboId = pid;
                        lig.Ini = p.StartStructureId;
                        lig.Fim = p.EndStructureId;

                        AdicionarLigacao(mapa, lig.Ini, lig);
                        if (lig.Fim != lig.Ini) AdicionarLigacao(mapa, lig.Fim, lig);
                    }

                    // 5) Cadeia de estruturas da selecionada para jusante
                    List<ObjectId> cadeia = ObterCadeiaJusante(per.ObjectId, mapa);

                    // 6) Calcular os novos nomes (tipo preservado, só o número muda)
                    List<ItemRenum> itens = new List<ItemRenum>();
                    foreach (ObjectId sid in cadeia)
                    {
                        Structure s = (Structure)tr.GetObject(sid, OpenMode.ForRead);
                        string nome = s.Name ?? string.Empty;
                        Match m = PadraoNome.Match(nome);

                        if (!m.Success)
                        {
                            if (sid == per.ObjectId)
                            {
                                ed.WriteMessage("\n[RENUMPV] O nome da estrutura selecionada (\"" + nome +
                                                "\") não segue o padrão PV/PVE/TL - número. Nada foi alterado.");
                                return;
                            }
                            ed.WriteMessage("\n[AVISO] Estrutura \"" + nome + "\" fora do padrão: ignorada (não consome número).");
                            continue;
                        }

                        ItemRenum item = new ItemRenum();
                        item.Id = sid;
                        item.NomeAntigo = nome;
                        item.NomeNovo = m.Groups["prefixo"].Value + numero.ToString();
                        itens.Add(item);
                        numero++;
                    }

                    // 7) Verificar conflito com estruturas da rede que NÃO serão renomeadas
                    HashSet<ObjectId> alvo = new HashSet<ObjectId>();
                    foreach (ItemRenum it in itens) alvo.Add(it.Id);

                    HashSet<string> emUso = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (ObjectId sid in rede.GetStructureIds())
                    {
                        if (alvo.Contains(sid)) continue;
                        Structure o = (Structure)tr.GetObject(sid, OpenMode.ForRead);
                        if (!string.IsNullOrEmpty(o.Name)) emUso.Add(o.Name);
                    }

                    bool conflito = false;
                    foreach (ItemRenum it in itens)
                    {
                        if (emUso.Contains(it.NomeNovo))
                        {
                            ed.WriteMessage("\n[CONFLITO] \"" + it.NomeNovo + "\" já existe em outra estrutura da rede (não renumerada).");
                            conflito = true;
                        }
                    }
                    if (conflito)
                    {
                        ed.WriteMessage("\n[RENUMPV] Nada foi alterado. Escolha outro número inicial.");
                        return;
                    }

                    // 8) Renomear em duas passadas.
                    //    Passada 1: nomes temporários (evita colisão entre nomes da própria cadeia,
                    //    ex.: PV - 22 virando PV - 3 enquanto outra estrutura ainda se chama PV - 3).
                    //    Passada 2: nomes definitivos.
                    int alterados = 0;
                    for (int i = 0; i < itens.Count; i++)
                    {
                        if (itens[i].NomeAntigo == itens[i].NomeNovo) continue;
                        Structure s = (Structure)tr.GetObject(itens[i].Id, OpenMode.ForWrite);
                        s.Name = "~RENUMPV_TMP_" + i.ToString();
                    }
                    for (int i = 0; i < itens.Count; i++)
                    {
                        if (itens[i].NomeAntigo == itens[i].NomeNovo) continue;
                        Structure s = (Structure)tr.GetObject(itens[i].Id, OpenMode.ForWrite);
                        s.Name = itens[i].NomeNovo;
                        ed.WriteMessage("\n  " + itens[i].NomeAntigo + "  ->  " + itens[i].NomeNovo);
                        alterados++;
                    }

                    tr.Commit();
                    ed.WriteMessage("\n[RENUMPV] Concluído. Rede: " + rede.Name +
                                    " | Estruturas na cadeia: " + cadeia.Count +
                                    " | Renomeadas: " + alterados);
                }
                catch (System.Exception ex)
                {
                    // Qualquer erro desfaz tudo (inclusive os nomes temporários)
                    tr.Abort();
                    ed.WriteMessage("\n[ERRO] RENUMPV: " + ex.Message + " (nenhuma alteração foi aplicada)");
                }
            }
        }

        private static void AdicionarLigacao(Dictionary<ObjectId, List<LigacaoTubo>> mapa, ObjectId estrutura, LigacaoTubo lig)
        {
            if (estrutura.IsNull) return;
            List<LigacaoTubo> lista;
            if (!mapa.TryGetValue(estrutura, out lista))
            {
                lista = new List<LigacaoTubo>();
                mapa[estrutura] = lista;
            }
            lista.Add(lig);
        }

        // Percorre a rede linear a partir da estrutura inicial, sempre para jusante.
        // - Primeiro passo: segue o tubo que SAI da estrutura selecionada (StartStructureId == selecionada).
        //   O tubo que chega nela (montante) é ignorado.
        // - Passos seguintes: segue o único tubo da estrutura atual que não é o tubo pelo qual chegamos.
        // - Termina quando não há mais tubo de saída (última estrutura) ou ao detectar repetição.
        private static List<ObjectId> ObterCadeiaJusante(ObjectId inicial, Dictionary<ObjectId, List<LigacaoTubo>> mapa)
        {
            List<ObjectId> cadeia = new List<ObjectId>();
            HashSet<ObjectId> visitadas = new HashSet<ObjectId>();

            cadeia.Add(inicial);
            visitadas.Add(inicial);

            ObjectId atual = inicial;
            ObjectId tuboChegada = ObjectId.Null;

            while (true)
            {
                List<LigacaoTubo> ligados;
                if (!mapa.TryGetValue(atual, out ligados)) break;

                LigacaoTubo proximo = null;
                foreach (LigacaoTubo lig in ligados)
                {
                    if (lig.TuboId == tuboChegada) continue;                 // não voltar
                    if (tuboChegada.IsNull && lig.Ini != atual) continue;     // 1º passo: só o tubo que sai da selecionada
                    proximo = lig;
                    break;
                }
                if (proximo == null) break;

                ObjectId outra = (proximo.Ini == atual) ? proximo.Fim : proximo.Ini;
                if (outra.IsNull || visitadas.Contains(outra)) break;

                cadeia.Add(outra);
                visitadas.Add(outra);
                tuboChegada = proximo.TuboId;
                atual = outra;
            }

            return cadeia;
        }
    }
}
