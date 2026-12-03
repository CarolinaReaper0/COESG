using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;

[assembly: CommandClass(typeof(COESG.RedDecMinCommand))]

namespace COESG
{
    /// <summary>
    /// REDDECMIN
    /// Percorre a rede de montante para jusante (sentido início -> fim de cada tubo).
    /// Se a declividade do tubo &lt; mínima, rebaixa a inversão FINAL.
    /// O PV de jusante fica rebaixado; os tubos que saem dele têm a inversão
    /// INICIAL rebaixada até o fundo do PV (menor inversão final dos tubos que chegam).
    /// </summary>
    public class RedDecMinCommand
    {
        private const double TOL = 1e-6;

        private class PipeInfo
        {
            public ObjectId Ini;
            public ObjectId Fim;
        }

        [CommandMethod("REDDECMIN")]
        public void RedDecMin()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Database db = doc.Database;
            Editor ed = doc.Editor;

            // 1) Selecionar elemento da rede
            PromptEntityOptions peo = new PromptEntityOptions("\nSelecione um tubo ou estrutura da rede: ");
            peo.SetRejectMessage("\nSelecione um Pipe ou Structure.");
            peo.AddAllowedClass(typeof(Pipe), false);
            peo.AddAllowedClass(typeof(Structure), false);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;

            // 2) Declividade mínima (em %)
            PromptDoubleOptions pdo = new PromptDoubleOptions("\nDeclividade mínima em % (ex.: 0.5 = 0,5% = 0,005 m/m)");
            pdo.AllowNegative = false;
            pdo.AllowZero = false;
            pdo.DefaultValue = 0.5;
            pdo.UseDefaultValue = true;
            PromptDoubleResult pdr = ed.GetDouble(pdo);
            if (pdr.Status != PromptStatus.OK) return;
            double declMin = pdr.Value / 100.0;   // m/m

            int alterados = 0, jaOk = 0, erros = 0, naoProcessados = 0;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                try
                {
                    Part parte = (Part)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                    Network rede = (Network)tr.GetObject(parte.NetworkId, OpenMode.ForRead);
                    ObjectIdCollection pipeIds = rede.GetPipeIds();

                    ed.WriteMessage("\n[REDDECMIN] Rede: " + rede.Name + " | Tubos: " + pipeIds.Count +
                                    " | Decl. mín.: " + pdr.Value.ToString("F3") + "% (" + declMin.ToString("F5") + " m/m)");

                    // --- Montar o grafo da rede ---
                    Dictionary<ObjectId, PipeInfo> info = new Dictionary<ObjectId, PipeInfo>();
                    Dictionary<ObjectId, List<ObjectId>> entrantes = new Dictionary<ObjectId, List<ObjectId>>(); // PV -> tubos que chegam
                    Dictionary<ObjectId, List<ObjectId>> saintes = new Dictionary<ObjectId, List<ObjectId>>();   // PV -> tubos que saem

                    foreach (ObjectId pid in pipeIds)
                    {
                        Pipe p = (Pipe)tr.GetObject(pid, OpenMode.ForRead);
                        PipeInfo pi = new PipeInfo();
                        pi.Ini = p.StartStructureId;
                        pi.Fim = p.EndStructureId;
                        info[pid] = pi;

                        if (!pi.Fim.IsNull)
                        {
                            if (!entrantes.ContainsKey(pi.Fim)) entrantes[pi.Fim] = new List<ObjectId>();
                            entrantes[pi.Fim].Add(pid);
                        }
                        if (!pi.Ini.IsNull)
                        {
                            if (!saintes.ContainsKey(pi.Ini)) saintes[pi.Ini] = new List<ObjectId>();
                            saintes[pi.Ini].Add(pid);
                        }
                    }

                    // --- Ordenação topológica (montante -> jusante) ---
                    Dictionary<ObjectId, int> pendentes = new Dictionary<ObjectId, int>();
                    Queue<ObjectId> fila = new Queue<ObjectId>();
                    foreach (ObjectId pid in pipeIds)
                    {
                        int n = 0;
                        ObjectId ini = info[pid].Ini;
                        if (!ini.IsNull && entrantes.ContainsKey(ini)) n = entrantes[ini].Count;
                        pendentes[pid] = n;
                        if (n == 0) fila.Enqueue(pid);
                    }

                    List<ObjectId> ordem = new List<ObjectId>();
                    while (fila.Count > 0)
                    {
                        ObjectId id = fila.Dequeue();
                        ordem.Add(id);
                        ObjectId fim = info[id].Fim;
                        List<ObjectId> lista;
                        if (!fim.IsNull && saintes.TryGetValue(fim, out lista))
                        {
                            foreach (ObjectId prox in lista)
                            {
                                pendentes[prox]--;
                                if (pendentes[prox] == 0) fila.Enqueue(prox);
                            }
                        }
                    }

                    naoProcessados = pipeIds.Count - ordem.Count;
                    if (naoProcessados > 0)
                        ed.WriteMessage("\n[AVISO] " + naoProcessados + " tubo(s) não puderam ser ordenados (ciclo/rede em anel) e serão ignorados.");

                    // --- Processar tubo a tubo ---
                    HashSet<ObjectId> rebaixados = new HashSet<ObjectId>(); // PVs que tiveram um tubo de chegada rebaixado

                    foreach (ObjectId id in ordem)
                    {
                        Pipe pipe = null;
                        try
                        {
                            pipe = (Pipe)tr.GetObject(id, OpenMode.ForWrite);
                            PipeInfo pi = info[id];

                            double raio = pipe.InnerDiameterOrWidth / 2.0;
                            Point3d p0 = pipe.StartPoint;
                            Point3d p1 = pipe.EndPoint;

                            double dx = p1.X - p0.X;
                            double dy = p1.Y - p0.Y;
                            double L = System.Math.Sqrt(dx * dx + dy * dy);
                            if (L < TOL)
                            {
                                ed.WriteMessage("\n  [AVISO] " + pipe.Name + ": comprimento 2D nulo, ignorado.");
                                continue;
                            }

                            double invIni0 = p0.Z - raio;
                            double invFim0 = p1.Z - raio;
                            double decl0 = (invIni0 - invFim0) / L;

                            bool mudou = false;

                            // (a) Início: acompanhar o rebaixamento do PV de montante
                            if (!pi.Ini.IsNull && rebaixados.Contains(pi.Ini))
                            {
                                double fundo = FundoPV(tr, entrantes, pi.Ini);
                                if (!double.IsNaN(fundo) && invIni0 > fundo + TOL)
                                {
                                    pipe.StartPoint = new Point3d(p0.X, p0.Y, fundo + raio);
                                    mudou = true;
                                }
                            }

                            // Reler pontos após possível alteração
                            p0 = pipe.StartPoint;
                            p1 = pipe.EndPoint;
                            double invIni = p0.Z - raio;
                            double invFim = p1.Z - raio;
                            double decl = (invIni - invFim) / L;

                            // (b) Fim: garantir declividade mínima
                            if (decl < declMin - 1e-9)
                            {
                                double novoInvFim = invIni - declMin * L;
                                pipe.EndPoint = new Point3d(p1.X, p1.Y, novoInvFim + raio);
                                mudou = true;
                                if (!pi.Fim.IsNull) rebaixados.Add(pi.Fim);
                            }

                            if (mudou)
                            {
                                double iniF = pipe.StartPoint.Z - raio;
                                double fimF = pipe.EndPoint.Z - raio;
                                double declF = (iniF - fimF) / L;
                                ed.WriteMessage("\n  " + pipe.Name +
                                    ": Inv ini " + invIni0.ToString("F3") + "->" + iniF.ToString("F3") +
                                    " | Inv fim " + invFim0.ToString("F3") + "->" + fimF.ToString("F3") +
                                    " | Decl " + (decl0 * 100).ToString("F3") + "%->" + (declF * 100).ToString("F3") + "%");
                                alterados++;
                            }
                            else
                            {
                                jaOk++;
                            }
                        }
                        catch (System.Exception exPipe)
                        {
                            erros++;
                            string nome = pipe != null ? pipe.Name : id.ToString();
                            ed.WriteMessage("\n  [ERRO] " + nome + ": " + exPipe.Message);
                        }
                    }

                    tr.Commit();
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage("\n[ERRO] " + ex.Message);
                    tr.Abort();
                    return;
                }
            }

            ed.WriteMessage("\n[REDDECMIN] Concluído. Alterados: " + alterados +
                            " | Já atendiam: " + jaOk +
                            " | Ignorados (ciclo): " + naoProcessados +
                            " | Erros: " + erros);
        }

        // Fundo do PV = menor inversão final entre os tubos que chegam nele (lida na hora, já atualizada).
        private static double FundoPV(Transaction tr, Dictionary<ObjectId, List<ObjectId>> entrantes, ObjectId pv)
        {
            double fundo = double.NaN;
            List<ObjectId> lista;
            if (!entrantes.TryGetValue(pv, out lista)) return fundo;

            foreach (ObjectId qid in lista)
            {
                Pipe q = (Pipe)tr.GetObject(qid, OpenMode.ForRead);
                double inv = q.EndPoint.Z - q.InnerDiameterOrWidth / 2.0;
                if (double.IsNaN(fundo) || inv < fundo) fundo = inv;
            }
            return fundo;
        }
    }
}
