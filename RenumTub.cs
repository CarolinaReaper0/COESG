using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;

[assembly: CommandClass(typeof(COESG.RenumTubCommand))]

namespace COESG
{
    /// <summary>
    /// RENUMTUB
    /// Renumera os tubos da rede a partir do tubo selecionado, no sentido
    /// montante -> jusante (StartStructureId -> EndStructureId), usando o nome
    /// "{NomeDaRede} - {Número}". Redes ramificadas são percorridas em largura (BFS)
    /// com ordem determinística (pelo handle do tubo).
    /// </summary>
    public class RenumTubCommand
    {
        // Estruturas das pontas de um tubo
        private class PipeInfo
        {
            public ObjectId Ini;
            public ObjectId Fim;
        }

        // Item que será renomeado
        private class ItemRenum
        {
            public ObjectId Id;
            public string NomeAntigo;
            public string NomeNovo;
        }

        [CommandMethod("RENUMTUB")]
        public void RenumTub()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Database db = doc.Database;
            Editor ed = doc.Editor;

            // 1) Seleção do tubo inicial (somente Pipe é aceito)
            PromptEntityOptions peo = new PromptEntityOptions("\nSelecione o tubo inicial: ");
            peo.SetRejectMessage("\nO objeto selecionado não é um tubo (Pipe).");
            peo.AddAllowedClass(typeof(Pipe), true);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;

            // 2) Número inicial (padrão 1; sem zero nem negativos)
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
                    // 3) Tubo selecionado -> rede a que pertence
                    Pipe tuboSel = (Pipe)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                    ObjectId redeId = tuboSel.NetworkId;

                    Autodesk.Civil.ApplicationServices.CivilDocument civilDoc =
                        Autodesk.Civil.ApplicationServices.CivilApplication.ActiveDocument;
                    if (redeId.IsNull || !civilDoc.GetPipeNetworkIds().Contains(redeId))
                    {
                        ed.WriteMessage("\n[RENUMTUB] O tubo não pertence a uma rede de tubulação do desenho.");
                        return;
                    }

                    Network rede = (Network)tr.GetObject(redeId, OpenMode.ForRead);
                    string nomeRede = rede.Name ?? string.Empty;
                    ObjectIdCollection pipeIds = rede.GetPipeIds();

                    // 4) Grafo da rede: tubo -> estruturas das pontas; estrutura -> tubos que saem dela
                    Dictionary<ObjectId, PipeInfo> info = new Dictionary<ObjectId, PipeInfo>();
                    Dictionary<ObjectId, List<ObjectId>> saintes = new Dictionary<ObjectId, List<ObjectId>>();

                    foreach (ObjectId pid in pipeIds)
                    {
                        Pipe p = (Pipe)tr.GetObject(pid, OpenMode.ForRead);
                        PipeInfo pi = new PipeInfo();
                        pi.Ini = p.StartStructureId;
                        pi.Fim = p.EndStructureId;
                        info[pid] = pi;

                        if (!pi.Ini.IsNull)
                        {
                            List<ObjectId> lista;
                            if (!saintes.TryGetValue(pi.Ini, out lista))
                            {
                                lista = new List<ObjectId>();
                                saintes[pi.Ini] = lista;
                            }
                            lista.Add(pid);
                        }
                    }

                    // Ordem determinística dos ramos: pelo handle do tubo
                    foreach (List<ObjectId> lista in saintes.Values)
                        lista.Sort((a, b) => a.Handle.Value.CompareTo(b.Handle.Value));

                    // 5) Sequência de tubos a partir do selecionado
                    List<ObjectId> sequencia = ObterSequenciaTubos(per.ObjectId, info, saintes);

                    // 6) Novos nomes: "{NomeDaRede} - {Número}"
                    List<ItemRenum> itens = new List<ItemRenum>();
                    foreach (ObjectId tid in sequencia)
                    {
                        Pipe p = (Pipe)tr.GetObject(tid, OpenMode.ForRead);

                        ItemRenum item = new ItemRenum();
                        item.Id = tid;
                        item.NomeAntigo = p.Name ?? string.Empty;
                        item.NomeNovo = nomeRede + " - " + numero.ToString();
                        itens.Add(item);
                        numero++;
                    }

                    // 7) Conflito com tubos da rede que NÃO fazem parte da sequência
                    HashSet<ObjectId> alvo = new HashSet<ObjectId>();
                    foreach (ItemRenum it in itens) alvo.Add(it.Id);

                    HashSet<string> emUso = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (ObjectId pid in pipeIds)
                    {
                        if (alvo.Contains(pid)) continue;
                        Pipe o = (Pipe)tr.GetObject(pid, OpenMode.ForRead);
                        if (!string.IsNullOrEmpty(o.Name)) emUso.Add(o.Name);
                    }

                    bool conflito = false;
                    foreach (ItemRenum it in itens)
                    {
                        if (emUso.Contains(it.NomeNovo))
                        {
                            ed.WriteMessage("\n[CONFLITO] O nome \"" + it.NomeNovo + "\" já existe em outro tubo da rede.");
                            conflito = true;
                        }
                    }
                    if (conflito)
                    {
                        ed.WriteMessage("\n[RENUMTUB] Nada foi alterado. Escolha outro número inicial.");
                        return;
                    }

                    // 8) Renomear em duas etapas
                    //    Etapa 1: nomes temporários únicos (evita colisão entre nomes da própria sequência)
                    for (int i = 0; i < itens.Count; i++)
                    {
                        Pipe p = (Pipe)tr.GetObject(itens[i].Id, OpenMode.ForWrite);
                        p.Name = "~RENUMTUB_TMP_" + (i + 1).ToString();
                    }

                    //    Etapa 2: nomes finais
                    int renomeados = 0;
                    for (int i = 0; i < itens.Count; i++)
                    {
                        Pipe p = (Pipe)tr.GetObject(itens[i].Id, OpenMode.ForWrite);
                        p.Name = itens[i].NomeNovo;
                        ed.WriteMessage("\n  " + itens[i].NomeAntigo + "  ->  " + itens[i].NomeNovo);
                        if (itens[i].NomeAntigo != itens[i].NomeNovo) renomeados++;
                    }

                    tr.Commit();
                    ed.WriteMessage("\n[RENUMTUB] Concluído." +
                                    "\nRede: " + nomeRede +
                                    "\nTubos processados: " + itens.Count +
                                    "\nRenomeados: " + renomeados);
                }
                catch (System.Exception ex)
                {
                    // Qualquer erro desfaz tudo (inclusive os nomes temporários)
                    tr.Abort();
                    ed.WriteMessage("\n[ERRO] RENUMTUB: " + ex.Message + "\nNenhuma alteração foi aplicada.");
                }
            }
        }

        // Percorre a rede em largura (BFS) a partir do tubo inicial, sempre para jusante:
        // o próximo(s) tubo(s) são os que saem da estrutura final (EndStructureId) do tubo atual.
        // - O tubo inicial é sempre o primeiro da sequência.
        // - HashSet de visitados evita repetir tubos e travar em redes com ciclos.
        // - As listas de saída já vêm ordenadas por handle, então o resultado é determinístico.
        private static List<ObjectId> ObterSequenciaTubos(
            ObjectId tuboInicial,
            Dictionary<ObjectId, PipeInfo> info,
            Dictionary<ObjectId, List<ObjectId>> saintes)
        {
            List<ObjectId> sequencia = new List<ObjectId>();
            HashSet<ObjectId> visitados = new HashSet<ObjectId>();
            Queue<ObjectId> fila = new Queue<ObjectId>();

            fila.Enqueue(tuboInicial);
            visitados.Add(tuboInicial);

            while (fila.Count > 0)
            {
                ObjectId atual = fila.Dequeue();
                sequencia.Add(atual);

                PipeInfo pi;
                if (!info.TryGetValue(atual, out pi)) continue;
                if (pi.Fim.IsNull) continue;                       // última ponta sem estrutura: fim do ramo

                List<ObjectId> proximos;
                if (!saintes.TryGetValue(pi.Fim, out proximos)) continue;

                foreach (ObjectId prox in proximos)
                {
                    if (visitados.Add(prox))                       // Add retorna false se já visitado
                        fila.Enqueue(prox);
                }
            }

            return sequencia;
        }
    }
}
