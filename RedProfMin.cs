using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using Autodesk.Civil.DatabaseServices;

[assembly: CommandClass(typeof(COESG.RedProfMinCommand))]

namespace COESG
{
    /// <summary>
    /// REDPROFMIN
    /// Ajusta a inversão dos tubos nas estruturas das pontas para
    /// (cota da tampa - profundidade informada).
    /// </summary>
    public class RedProfMinCommand
    {
        // false = ajusta TODOS os PVs para a profundidade informada (mais rasos e mais fundos)
        // true  = só aprofunda os que estão mais rasos que a profundidade informada
        private const bool SOMENTE_APROFUNDAR = false;

        private const double TOL = 1e-6;

        [CommandMethod("REDPROFMIN")]
        public void RedProfMin()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Database db = doc.Database;
            Editor ed = doc.Editor;

            PromptEntityOptions peo = new PromptEntityOptions("\nSelecione um tubo ou estrutura da rede: ");
            peo.SetRejectMessage("\nSelecione um Pipe ou Structure.");
            peo.AddAllowedClass(typeof(Pipe), false);
            peo.AddAllowedClass(typeof(Structure), false);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;

            PromptDoubleOptions pdo = new PromptDoubleOptions("\nProfundidade (cota da tampa - fundo interno do tubo)");
            pdo.AllowNegative = false;
            pdo.AllowZero = false;
            pdo.DefaultValue = 1.20;
            pdo.UseDefaultValue = true;
            PromptDoubleResult pdr = ed.GetDouble(pdo);
            if (pdr.Status != PromptStatus.OK) return;
            double prof = pdr.Value;

            int alterados = 0, jaOk = 0, ignorados = 0, erros = 0;

            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                try
                {
                    Part parte = (Part)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                    Network rede = (Network)tr.GetObject(parte.NetworkId, OpenMode.ForRead);
                    ObjectIdCollection pipeIds = rede.GetPipeIds();

                    ed.WriteMessage("\n[REDPROFMIN] Rede: " + rede.Name + " | Tubos: " + pipeIds.Count);

                    foreach (ObjectId pid in pipeIds)
                    {
                        Pipe pipe = null;
                        try
                        {
                            pipe = (Pipe)tr.GetObject(pid, OpenMode.ForWrite);

                            double raio = pipe.InnerDiameterOrWidth / 2.0;
                            Point3d p0 = pipe.StartPoint;
                            Point3d p1 = pipe.EndPoint;

                            double? novoZ0 = NovoZEixo(tr, pipe.StartStructureId, p0.Z, raio, prof);
                            double? novoZ1 = NovoZEixo(tr, pipe.EndStructureId, p1.Z, raio, prof);

                            bool temEstrutura = !pipe.StartStructureId.IsNull || !pipe.EndStructureId.IsNull;
                            if (!temEstrutura) { ignorados++; continue; }

                            if (novoZ0 == null && novoZ1 == null) { jaOk++; continue; }

                            string antes = "Inv ini " + (p0.Z - raio).ToString("F3") + " | Inv fim " + (p1.Z - raio).ToString("F3");

                            if (novoZ0 != null)
                                pipe.StartPoint = new Point3d(p0.X, p0.Y, novoZ0.Value);

                            if (novoZ1 != null)
                            {
                                // relê o ponto final, pois o Civil 3D pode ter recalculado algo ao mover o início
                                Point3d p1b = pipe.EndPoint;
                                pipe.EndPoint = new Point3d(p1b.X, p1b.Y, novoZ1.Value);
                            }

                            double iniNovo = pipe.StartPoint.Z - raio;
                            double fimNovo = pipe.EndPoint.Z - raio;
                            ed.WriteMessage("\n  " + pipe.Name + ": " + antes + "  ->  Inv ini " + iniNovo.ToString("F3") + " | Inv fim " + fimNovo.ToString("F3"));
                            alterados++;
                        }
                        catch (System.Exception exPipe)
                        {
                            erros++;
                            string nome = pipe != null ? pipe.Name : pid.ToString();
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

            ed.WriteMessage("\n[REDPROFMIN] Concluído. Alterados: " + alterados +
                            " | Já na profundidade: " + jaOk +
                            " | Sem estrutura: " + ignorados +
                            " | Erros: " + erros);
        }

        // Retorna a nova cota Z do EIXO do tubo naquela extremidade, ou null se não precisa mudar.
        private static double? NovoZEixo(Transaction tr, ObjectId structId, double zEixo, double raio, double prof)
        {
            if (structId.IsNull) return null;

            Structure s = (Structure)tr.GetObject(structId, OpenMode.ForRead);

            double invAtual = zEixo - raio;
            double invAlvo = s.RimElevation - prof;

            if (SOMENTE_APROFUNDAR && invAtual <= invAlvo + TOL) return null;
            if (!SOMENTE_APROFUNDAR && System.Math.Abs(invAtual - invAlvo) <= TOL) return null;

            return invAlvo + raio;
        }
    }
}
