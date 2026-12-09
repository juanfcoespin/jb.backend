using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TechTools.Core.Hana;
using System.Data;
using jbp.msg.sap;
using System.Threading;

namespace jbp.business.hana
{
    public class OrdenFabricacionBusiness
    {
        public static List<OrdenFabricacionLiberadaPesajeMsg> GetOfLiberadasPesaje(string codArticuloAFabricar = null, string codInsumo = null){
            var ms = new List<OrdenFabricacionLiberadaPesajeMsg>();
            var sql = @"
                select distinct
                    ""DocNum"",
                    ""CodArticulo"",
                    ""Articulo"",
                    ""Lote""
                from
                    ""JbFn_OFsConTSaPesaje""(?, ?, ?)
                order by
                    ""Lote"", ""DocNum""
            ";
            //lote del producto a fabricarse (para que se respete el orden de resarva de los lotes de los componentes)
            var parametros = new Dictionary<string, object> {
                { "@0", 0 },    //0 cuando no es necesario pasar el parametro
                { "@1", codArticuloAFabricar ?? "" },
                { "@2", (!string.IsNullOrEmpty(codArticuloAFabricar) && !string.IsNullOrEmpty(codInsumo)) ? codInsumo : "" }
            };
            
            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, parametros);
            foreach (DataRow dr in dt.Rows) {
                ms.Add(new OrdenFabricacionLiberadaPesajeMsg() { 
                    NumOrdenFabricacion=bc.GetInt(dr["DocNum"]),
                    CodigoArticulo= dr["CodArticulo"].ToString(),
                    Descripcion= dr["Articulo"].ToString(),
                    Lote= dr["Lote"].ToString()
                });
            }
            return ms;
        }
        public static OFMasComponentesMsg GetComponentesAPesarOfByDocNum(int docNum, string codInsumo = null)
        {
            var ms = new OFMasComponentesMsg();
            ms.NumOrdenFabricacion = docNum;
            var sql = string.Format(@"
            select 
             ""Id"",
             ""DocNum"",
             ""CodArticulo"",
             ""Articulo"",
             ""CodInsumo"",
             ""UnidadMedida"",
             ""Insumo"",
             ""BodegaDesde"",
             ""BodegaHasta"",
             ""Lote"",
             ""FechaVencimiento"",
             ""Observaciones"",
             ""IdST"",
             ""LoteInsumo"",
             sum(""CantidadPlanificada"") ""CantidadPlanificada"",
             sum(""Cantidad"") ""Cantidad"" --reservada del lote
            from 
             ""JbFn_OFsConTSaPesaje""(?, ?, ?)
            group by
             ""Id"",
             ""DocNum"",
             ""CodArticulo"",
             ""Articulo"",
             ""CodInsumo"",
             ""UnidadMedida"",
             ""Insumo"",
             ""BodegaDesde"",
             ""BodegaHasta"",
             ""Lote"",
             ""FechaVencimiento"",
             ""Observaciones"",
             ""IdST"",
             ""LoteInsumo""
            ");

            var parametros = new Dictionary<string, object> {
                { "@0", docNum },
                { "@1", "" },
                { "@2", codInsumo ?? "" }
            };

            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, parametros);

            //var bodegasComponentes = GetBodegasComponentes(docNum);
            string codInsumoAnterior = null;
            string codInsumoActual = null;
            var componente = new ComponentesMsg();
            foreach (DataRow dr in dt.Rows)
            {
                if (ms.CodArticulo == null) // para registrar la cabecera del mensaje
                {
                    ms.IdOf = bc.GetInt(dr["Id"].ToString());
                    ms.CodArticulo = dr["CodArticulo"].ToString();
                    ms.Descripcion = dr["Articulo"].ToString();
                    var docNumOf = bc.GetInt(dr["DocNum"]);
                    // bodega origen y destino para los componentes fraccionados
                    ms.BodegaDesde = dr["BodegaDesde"].ToString(); 
                    ms.BodegaHasta = dr["BodegaHasta"].ToString();
                    ms.LotePT = dr["Lote"].ToString();
                    ms.IdST = bc.GetInt(dr["IdST"]);
                }
                codInsumoActual = dr["CodInsumo"].ToString();
                if (codInsumoActual != null && (codInsumoActual != codInsumoAnterior))
                { //incluyo componente
                    componente = new ComponentesMsg
                    {
                        CodigoArticulo = dr["CodInsumo"].ToString(),
                        UnidadMedida = dr["UnidadMedida"].ToString(),
                        Descripcion = dr["Insumo"].ToString(),
                        //LineNumST = bc.GetInt(dr["LineNumST"]),
                        CantidadRequerida = bc.GetDecimal(dr["CantidadPlanificada"], 6),
                        CantidadesPorLote = new List<CantidadLoteOFMsg>()
                    };

                }
                //Añado lotes al componente nuevo o existente
                componente.CantidadesPorLote.Add(new CantidadLoteOFMsg
                {
                    Lote = dr["LoteInsumo"].ToString(),
                    Cantidad = bc.GetDecimal(dr["Cantidad"], 6),
                    FechaVence = dr["FechaVencimiento"].ToString(),
                    AnalisisMP = dr["Observaciones"].ToString(),
                }
                );
                if (codInsumoActual != null && (codInsumoActual != codInsumoAnterior))
                    ms.Componentes.Add(componente);
                codInsumoAnterior = codInsumoActual;
            }
            return ms;
        }
        private static List<CantidadLoteOFMsg> GetCantidadesPorLote(int docNumOF, string codigoArticulo)
        {
            var ms=new List<CantidadLoteOFMsg>();
            try
            {
                var sql = string.Format(@"
                    call ""JbSP_LotesTransferidosPorArticuloOF""(?, ?)
                ");
                var bc = new BaseCore();
                var dt=bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0" , docNumOF }, {"@1",codigoArticulo }
                });
                foreach (DataRow dr in dt.Rows) {
                    ms.Add(new CantidadLoteOFMsg
                    {
                        Lote = dr["Lote"].ToString(),
                        Cantidad = bc.GetDecimal(dr["Cantidad"],6),
                        FechaVence = dr["FechaVencimiento"].ToString(),
                        AnalisisMP = dr["Observaciones"].ToString(),
                    }); ;
                }
            }
            catch(Exception e){//en vez del lote se inyecta el error
                ms.Add(new CantidadLoteOFMsg
                {
                    Lote = string.Format("Error: {0}", e.Message)
                });
            }
            return ms;
        }

        internal static int GetIdByDocNum(int docNum)
        {
            var sql = string.Format(@"
                select
                ""Id""
                from
                 ""JbpVw_OrdenFabricacion""
                where
                 ""DocNum"" = ?
            ");
            return new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> { { "@0", docNum } });
        }

        internal static bool EstaLiberada(int idOF)
        {
            var estado = GetEstado(idOF);
            return estado == "Liberado";
        }

        public static string GetEstado(int idOF)
        {
            var sql = string.Format(@"
                select
                ""Estado""
                from
                 ""JbpVw_OrdenFabricacion""
                where
                 ""Id"" = ?
            ");
            return new BaseCore().GetScalarByQuery(sql, new Dictionary<string, object> { { "@0", idOF } });
        }

        public static object getOrdenFab(int DocNum)
        {
            var sql = string.Format(@"
                select
                t1.""Id"" ""IdST"",
	            t0.""Id"",
	            t0.""DocNum"",
	            t0.""CodArticulo"",
	            t0.""Articulo"",
	            t0.""Lote"",
	            t0.""FechaFabricacion"",
	            t0.""FechaInicio"",
	            t0.""FechaVencimiento"",
	            t0.""FechaFinalizacion"",
	            t0.""FechaCierre"",
	            t0.""FechaCreacion"",
	            t0.""Estado""
                from
                 ""JbpVw_OrdenFabricacion"" t0
                 inner join ""JbpVw_SolicitudTraslado"" t1 on t1.""DocNumOrdenFabricacion""=t0.""DocNum""
                where t0.""DocNum"" = ?
            ");
            var resp = new BaseCore().GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0" , DocNum }
                });

            if (resp != null && !string.IsNullOrEmpty(resp.ToString())){
                // toJSON
                return new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(resp.ToString());
            }
            return resp;
        }

        private static void ValidarCampaniaActiva(int idCampania){
            var sql = @"SELECT ESTADO FROM JB_CAMPANIA WHERE ID = ?";
            var estado = new BaseCore().GetScalarByQuery(sql, new Dictionary<string, object> { { "@0", idCampania } });
            if (string.Equals(estado?.Trim(), "FINALIZADO", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("No se puede modificar o eliminar una campaña que ya está finalizada.");
        }

        private static void InsertarDetalleCampania(BaseCore bc, object campaniaId, OrdenFabricacion of){
            var sqlDetalle = @"
                INSERT INTO JB_ORDENES_FAB_CAMP(
                    ID_CAMPANIA, NRO_OF, ID_ST, LOTE, FECHA_INICIO, FECHA_FINALIZACION, FECHA_FABRICACION, ESTADO_OF
                )
                VALUES(?, ?, ?, ?, ?, ?, ?, ?)";
            bc.ExecuteQueryTransaction(sqlDetalle, new Dictionary<string, object> {
                { "@0", campaniaId },
                { "@1", of.DocNum },
                { "@2", of.IdST },
                { "@3", string.IsNullOrWhiteSpace(of.Lote) ? (object)DBNull.Value : of.Lote.Trim() },
                { "@4", of.FechaInicio.HasValue ? (object)of.FechaInicio.Value.Date : DBNull.Value },
                { "@5", of.FechaFinalizacion.HasValue ? (object)of.FechaFinalizacion.Value.Date : DBNull.Value },
                { "@6", of.FechaFabricacion.HasValue ? (object)of.FechaFabricacion.Value.Date : DBNull.Value },
                { "@7", string.IsNullOrWhiteSpace(of.Estado) ? (object)DBNull.Value : of.Estado.Trim() }
            });
        }

        public static void crearCampania(CampaniaRequest datos)
        {
            BaseCore bc = new BaseCore();

            try{
                bc.BeginTransaction();
              
                // nueva campaña
                var sqlCampania = @"
                    INSERT INTO JB_CAMPANIA(NOMBRE, COD_ARTICULO, DESCRIPCION, FECHA_DESDE, FECHA_HASTA)
                    VALUES(?, ?, ?, ?, ?)";
                bc.ExecuteQueryTransaction(sqlCampania, new Dictionary<string, object>{
                        {"@0", datos.NombreCampania},
                        {"@1", string.IsNullOrWhiteSpace(datos.CodArticulo) ? (object)DBNull.Value : datos.CodArticulo.Trim()},
                        {"@2", string.IsNullOrWhiteSpace(datos.Descripcion) ? (object)DBNull.Value : datos.Descripcion.Trim()},
                        {"@3", datos.FechaDesde},
                        {"@4", datos.FechaHasta},
                    }
                );

                // Obtener el last ID
                var sqlId = @"SELECT CURRENT_IDENTITY_VALUE() FROM DUMMY";
                int campaniaId = bc.GetIntScalarTransaction(sqlId, null);

                // Insertar detalle
                if (datos.OrdenesFabricacion != null)
                    foreach (var of in datos.OrdenesFabricacion){
                        InsertarDetalleCampania(bc, campaniaId, of);
                    }

                bc.Commit();
            }catch{
                bc.Rollback();
                throw;
            }
        }

        public static DataTable listaCampanias(){
            var sql = @"
                SELECT *
                FROM JB_CAMPANIA
                ORDER BY 1 DESC
            ";
            return new BaseCore().GetDataTableByQuery(sql, null);
        }

        public static DataTable listaCampaniasActivas(){
            var sql = @"
                SELECT *
                FROM JB_CAMPANIA
                WHERE ESTADO = 'ACTIVA'
                ORDER BY 1 DESC
            ";
            return new BaseCore().GetDataTableByQuery(sql, null);
        }

        public static DataTable obtenerCampania(int id){
            var sqlDetalle = @"
                SELECT * FROM JB_ORDENES_FAB_CAMP
                WHERE ID_CAMPANIA = ?
                ORDER BY NRO_OF ASC
            ";
            return new BaseCore().GetDataTableByQuery(sqlDetalle, new Dictionary<string, object> { { "@0", id } });
        }

        public static void eliminarCampania(int id){
            ValidarCampaniaActiva(id);

            var sqlPesadas = @"
                SELECT COUNT(*)
                FROM JB_ORDENES_FAB_CAMP
                WHERE ID_CAMPANIA = ?
                  AND UPPER(COALESCE(ESTADO_PESAJE, '')) = 'FINALIZADO'
            ";
            int finalizadas = new BaseCore().GetIntScalarByQuery(sqlPesadas, new Dictionary<string, object> { { "@0", id } });
            if (finalizadas > 0)
                throw new InvalidOperationException("No se puede eliminar una campaña que tiene órdenes con pesaje finalizado.");

            var sql = @"DELETE FROM JB_CAMPANIA WHERE ID = ?";
            new BaseCore().Execute(sql, new Dictionary<string, object> { { "@0", id } });
        }

        public static void eliminarOfDeCampania(int nroOf, int idCampania){
            ValidarCampaniaActiva(idCampania);

            var sqlEstadoPesaje = @"
                SELECT ESTADO_PESAJE
                FROM JB_ORDENES_FAB_CAMP
                WHERE NRO_OF = ? AND ID_CAMPANIA = ?
            ";
            var estadoPesaje = new BaseCore().GetScalarByQuery(sqlEstadoPesaje, new Dictionary<string, object> {
                { "@0", nroOf },
                { "@1", idCampania }
            });
            if (string.Equals(estadoPesaje?.Trim(), "FINALIZADO", StringComparison.OrdinalIgnoreCase)){
                throw new InvalidOperationException("No se puede eliminar una OF cuyo pesaje ya está finalizado.");
            }

            var sql = @"DELETE FROM JB_ORDENES_FAB_CAMP WHERE NRO_OF = ? AND ID_CAMPANIA = ?";
            new BaseCore().Execute(sql, new Dictionary<string, object> { { "@0", nroOf }, { "@1", idCampania } });
        }

        public static void actualizarCampania(int id, CampaniaUpdate datos){
            ValidarCampaniaActiva(id);

            var sql = @"UPDATE JB_CAMPANIA SET DESCRIPCION = ?, FECHA_DESDE = ?, FECHA_HASTA = ? WHERE ID = ?";
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                { "@0", string.IsNullOrWhiteSpace(datos.Descripcion) ? (object)DBNull.Value : datos.Descripcion.Trim() },
                { "@1", datos.FechaDesde },
                { "@2", datos.FechaHasta },
                { "@3", id }
            });
        }

        public static void crearDetalleCampania(List<OrdenFabricacion> datos){
            if (datos == null || datos.Count == 0) return;

            foreach (var cid in datos.Select(d => d.campaniaId).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct()){
                if (int.TryParse(cid, out int idCampania))
                    ValidarCampaniaActiva(idCampania);
            }

            BaseCore bc = new BaseCore();
            try{
                bc.BeginTransaction();
                foreach (var of in datos){
                    InsertarDetalleCampania(bc, of.campaniaId, of);
                }
                bc.Commit();
            }catch{
                bc.Rollback();
                throw;
            }
        }

        public static DataTable buscarCampania_OF(string filter){
            int nroOf;
            bool isNumber = int.TryParse(filter, out nroOf);

            var resp = new DataTable();

            // buscar por OF
            if (isNumber && filter.Length > 6){
                var sql = @"
                    SELECT DISTINCT C.*
                    FROM JB_CAMPANIA C
                    LEFT JOIN JB_ORDENES_FAB_CAMP OC ON C.ID = OC.ID_CAMPANIA
                    WHERE OC.NRO_OF = ?
                    ORDER BY 1 DESC
                ";
                resp = new BaseCore().GetDataTableByQuery(sql, new Dictionary<string, object> { 
                    { "@0", nroOf }
                });
            }
            // buscar por nombre o código de artículo de campaña
            if (resp.Rows.Count == 0){
                var term = "%" + filter.ToLower() + "%";
                var sqlCampania = @"
                    SELECT *
                    FROM JB_CAMPANIA
                    WHERE lower(NOMBRE) LIKE ?
                       OR lower(COALESCE(COD_ARTICULO, '')) LIKE ?
                    ORDER BY 1 DESC
                ";
                resp = new BaseCore().GetDataTableByQuery(sqlCampania, new Dictionary<string, object> { 
                    { "@0", term },
                    { "@1", term }
                });
            }
            return resp;
        }

        public static DataTable buscarCampaniaPorFechas(string fechaInicio, string fechaFin){
            var sqlCampania = @"
                SELECT *
                FROM JB_CAMPANIA
                WHERE TO_DATE(FECHA_DESDE) >= TO_DATE(?) AND TO_DATE(FECHA_HASTA) <= TO_DATE(?)
                ORDER BY 1 DESC
            ";
            return new BaseCore().GetDataTableByQuery(sqlCampania, new Dictionary<string, object> { 
                { "@0", fechaInicio },
                { "@1", fechaFin }
            });
        }
    }
}
