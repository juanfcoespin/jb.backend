using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using jbp.msg;
using TechTools.Core.Hana;
using System.Data;
using jbp.msg.sap;
using System.Reflection;
using System.Runtime.CompilerServices;


namespace jbp.business.hana
{
    public class BodegaBusiness
    {
        public static string CondicionAlmacenamiento { get; private set; }
        public static string ResponsableEmpaque { get; private set; }
        public static string Error { get; private set; }

        public static List<SubNivelBodegaMsg> GetSubnivelesAlmacen()
        {
            var ms = new List<SubNivelBodegaMsg>();
            var sql = @"
               select
                ""Id"",
                ""Codigo"", 
                ""Descripcion""
               from ""JbpVw_SubNivelesAlmacen""
               where 
                ""Descripcion"" is not null
                and ""Codigo"" not like '%SYSTEM%'
                and (
                    ""Descripcion"" like 'PERCHA%'
                    OR ""Descripcion"" like 'NIVEL%'
                    OR ""Descripcion"" like 'SECCION%'
                    OR ""Descripcion"" like 'UBICACIÓN%'
                )
              order by
                ""Codigo""
            ";
            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql,null);
            if (dt != null && dt.Rows.Count > 0)
            {
                foreach (DataRow dr in dt.Rows){
                    ms.Add(new SubNivelBodegaMsg{
                        id = bc.GetInt(dr["ID"]),
                        codigo = dr["Codigo"].ToString(),
                        descripcion = dr["Descripcion"].ToString()
                    });
                }
            }
            return ms;
        }

        public static List<FactReservaMsg> GetFacturasReservaPorProveedor(string codProveedor)
        {
            /*
                Todos los proveedores que tengan asociadas facturas de reserva con cantidades pendientes por recibir
                */
            var ms = new List<FactReservaMsg>();
            var sql = string.Format(@"
                select 
	                t0.""Id"",
                    t0.""DocNum"",
                    t0.""CodProveedor"",
                    to_char(t0.""Fecha"", 'yyyy-mm-dd') ""Fecha"",
                    t3.""CodArticulo"",
                    t3.""Articulo"",
                    t1.""NumLinea"" ""LineNum"",
                    t1.""Cantidad"" ""Pedido"",
                    t1.""Cantidad"" - ifnull(t2.""Cantidad"", 0) ""Pendiente"",
                    t3.""UnidadMedida""
                from
                    ""JbpVw_FacturasProveedores"" t0 inner join
                    ""JbpVw_FacturaProveedorLinea"" t1 on t1.""IdFactProveedor"" = t0.""Id"" inner join
                    ""JbpVw_Articulos"" t3 on t3.""CodArticulo"" = t1.""CodArticulo"" left outer join
                    ""JbpVw_EntradaMercanciaLinea"" t2 on
                        t2.""BaseEntry"" = t0.""Id""
                        and t2.""IdTipoDocumento"" = 18--factura de reserva
                    and t2.""CodArticulo"" = t1.""CodArticulo""
                where
                    t0.""CodProveedor"" = ?
                    and t0.""FacturaDeReserva"" = 'Si'
                    and t0.""Cancelado"" = 'No'
                    and t0.""Estado"" = 'Abierto'
                    and t1.""Cantidad"" - ifnull(t2.""Cantidad"", 0) > 0 -- CantPendiente
                    and t2.""LineStatus"" is null or t2.""LineStatus""='O' -- si no existe EM ó si la linea de la EM esta abierta
            ");
            var bc= new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0", codProveedor }
            });
            var detalle=new List<DetalleMsg>();
            foreach (DataRow dr in dt.Rows)
            {
                detalle.Add(new DetalleMsg
                {
                    id = dr["Id"].ToString(),
                    docNum = dr["DocNum"].ToString(),
                    codProveedor = dr["CodProveedor"].ToString(),
                    fecha = dr["Fecha"].ToString(),
                    codArticulo = dr["CodArticulo"].ToString(),
                    articulo = dr["Articulo"].ToString(),
                    pedido = bc.GetDecimal(dr["Pedido"]),
                    pendiente = bc.GetDecimal(dr["Pendiente"]),
                    unidadMedida = dr["UnidadMedida"].ToString(),
                    LineNum = bc.GetInt(dr["LineNum"])
                });
            }
            detalle.ForEach(det => {
                //si no lo encuentra en el detalle crea una nueva factura de reserva
                if (ms.FindAll(p => p.DocNumOrigen == det.docNum).Count == 0)
                {
                    ms.Add(new FactReservaMsg
                    {
                        IdDocOrigen = det.id,
                        DocNumOrigen = det.docNum,
                        CodProveedor = det.codProveedor,
                        Fecha = det.fecha,
                        Lineas = new List<object>(),
                    });
                }
            });
            ms.ForEach(fr =>
            {
                var lineasDetalle = detalle.FindAll(d => d.docNum == fr.DocNumOrigen);
                lineasDetalle.ForEach(l => {
                    fr.Lineas.Add(new
                    {
                        CodArticulo = l.codArticulo,
                        Articulo = l.articulo,
                        CantidadPedido = l.pedido,
                        CantidadPendiente = l.pendiente,
                        UnidadMedida = l.unidadMedida,
                        LineNum=l.LineNum
                    });                
                });
            });
            return ms;
        }


        public static msDetArticuloPorLote GetLotesConStockByCodArticulo(string codArticulo, string tipoEtiqueta = "digital") {
            try
            {
                var ms = GetDetArticuloQR(codArticulo, tipoEtiqueta, null);
                ms.Lotes.ForEach(item =>
                {
                    item.Cantidad = GetCantidadArticuloPorLote(item.Lote, codArticulo);
                });
                ms.Lotes = ms.Lotes.FindAll(l => l.Cantidad > 0);
                return ms;
            }
            catch (Exception e)
            {
                return new msDetArticuloPorLote
                {
                    Error = e.Message
                };
            }
        }

        private static decimal GetCantidadArticuloPorLote(string lote, string codArticulo)
        {
            try
            {
                var sql = string.Format(@"
                select 
                 sum(t0.""Cantidad"")
                from 
                 ""JbpVw_CantidadesPorLote"" t0 inner join
                 ""JbpVw_Lotes"" t1 on t1.""Id""=t0.""IdLote""
                where
                 t0.""CodBodega"" not in ('EMP1', 'CONTM1', 'BAJ1') --para el producto terminado
                 and t1.""Lote""=?
                 and t0.""CodArticulo""=?
                ");
                return new BaseCore().GetDecimalScalarByQuery(sql, new Dictionary<string, object> {
                    { "@0", lote },
                    { "@1", codArticulo }
                });
            }
            catch {
                return 0;
            }
        }

        /*public static object GetLotesConStockByCodArticulo(string codArticulo)
        {
            try { 
                var lotes=new List<object>();
                var sql = String.Format(@"
                    select
                     t0.""CodArticulo"",
                     t2.""Articulo"",
                     t2.""UnidadMedida"",
                     t1.""Fabricante"",
                     t1.""LoteProveedor"",
                     t1.""Lote"",
                     ifnull(t1.""Bultos"",0) ""Bultos"",
                     to_char(t1.""FechaIngreso"", 'yyyy-mm-dd') ""FechaIngreso"",
                     to_char(t1.""FechaFabricacion"", 'yyyy-mm-dd') ""FechaFabricacion"",
                     to_char(t1.""FechaVencimiento"", 'yyyy-mm-dd') ""FechaVencimiento"",
                     to_char(t1.""FechaRetesteo"", 'yyyy-mm-dd') ""FechaRetesteo"",
                     sum(t0.""Cantidad"") ""Cantidad""
                    from
                     ""JbpVw_CantidadesPorLote"" t0 inner join
                     ""JbpVw_Lotes"" t1 on t1.""Id"" = t0.""IdLote"" inner join
                     ""JbpVw_Articulos"" t2 on t2.""CodArticulo"" = t0.""CodArticulo""
                    where
                     t0.""CodArticulo"" = '{0}'
                    group by
                     t0.""CodArticulo"",
                     t2.""Articulo"",
                     t2.""UnidadMedida"",
                     t1.""Fabricante"",
                     t1.""LoteProveedor"",
                     t1.""Lote"",
                     t1.""Bultos"",
                     t1.""FechaIngreso"",
                     t1.""FechaFabricacion"",
                     t1.""FechaVencimiento"",
                     t1.""FechaRetesteo""
                    having
                     sum(t0.""Cantidad"") > 0
                    order by
                     t1.""Fabricante"",
                     t1.""Lote""
                ", codArticulo);
                var bc = new BaseCore();
                var dt = bc.GetDataTableByQuery(sql);
                foreach (DataRow dr in dt.Rows)
                {
                    lotes.Add(
                        new 
                        {
                            CodArticulo = dr["CodArticulo"].ToString(),
                            Articulo = dr["Articulo"].ToString(),
                            Cantidad = bc.GetDecimal(dr["Cantidad"], 4),
                            UnidadMedida = dr["UnidadMedida"].ToString(),
                            Fabricante = dr["Fabricante"].ToString(),
                            Lote = dr["Lote"].ToString(),
                            LoteFabricante = dr["LoteProveedor"].ToString(),
                            Bultos = bc.GetInt(dr["Bultos"]),
                            FechaIngreso = dr["FechaIngreso"].ToString(),
                            FechaFabricacion = dr["FechaFabricacion"].ToString(),
                            FechaVencimiento = dr["FechaVencimiento"].ToString(),
                            FechaRetest = dr["FechaRetesteo"].ToString(),
                        }
                    ); 
                }
                return new{
                    Lotes=lotes
                };
            }
            catch (Exception e)
            {
                return new {
                    Error = e.Message
                };
            }
            
        }*/

        public static object GetArticulosConStock(){
            try{
                var articulos = new List<object>();
                var sql = @"
                   select
                    distinct
                    t0.""CodArticulo"",
                    t1.""Articulo""
                   from 
                    ""JbpVw_CantidadesPorLote"" t0 inner join
                    ""JbpVw_Articulos"" t1 on t1.""CodArticulo"" = t0.""CodArticulo""
                   where 
                    ""Cantidad"">0
                  order by 2
                ";
                var bc = new BaseCore();
                var dt = bc.GetDataTableByQuery(sql, null);
                if (dt != null && dt.Rows.Count > 0)
                    foreach (DataRow dr in dt.Rows){
                        articulos.Add(new{
                            CodArticulo = dr["CodArticulo"].ToString(),
                            name = dr["Articulo"].ToString()
                        });
                    }
                return new{
                    Articulos = articulos
                };
            }
            catch (Exception e) { 
                return new {Error=e.Message};
            }
        }
        public static DataTable articulosFind(string search)
        {
            var busqueda = (search ?? "").Trim();   //en caso de q se busque por por el codigo con el lector de codigo de barras
            var filtro = "%" + busqueda.ToLower() + "%";
            string sql = @"SELECT
                ""CodArticulo"",
                ""Articulo""
            FROM ""JbpVw_Articulos""
            WHERE ""Fases"" = 'Granel'
              AND ""Estado"" = 'Activo'
              AND (LOWER(""Articulo"") LIKE ? OR ""CodArticulo"" = ?)
            ORDER BY ""Articulo""";
            return new BaseCore().GetDataTableByQuery(sql, new Dictionary<string, object> {
                { "@0", filtro },
                { "@1", busqueda }
            });
        }

        public static void SetCantPesadaComponenteOF(CantPesadaComponenteOF me, bool rollBack)
        {
            var camposOf = GetCamposOF(me);
            string error = String.Empty;
            if (camposOf.Estado != "Liberado")
                error = string.Format("La Orden de Fabricación {0} del componente a fraccionar no está en estado liberado!!",
                    me.IdOf);

            if (me.CantPesada < camposOf.CantidadPlanificada)
            {
                error = string.Format("La cantidad pesada ({0}{3}) del articulo {1} no puede ser menor a la planificada ({2}{3})!!",
                    me.CantPesada,
                    me.CodArticulo,
                    camposOf.CantidadPlanificada,
                    camposOf.UnidadMedida);
            }

            if (!string.IsNullOrEmpty(error))
                throw new Exception(error);
            var cantidadPesasa = !rollBack ? me.CantPesada : 0;
            var sql = string.Format(@"
                update WOR1
                set U_JB_CANT_PESADA=?
                where 
                    ""DocEntry""=?
                    and ""ItemCode""=?
                
            ");
            new BaseCore().Execute(sql, new Dictionary<string, object> {
               {"@0", cantidadPesasa.ToString().Replace(",",".")},
               {"@1",me.IdOf},
               {"@2",me.CodArticulo}
            });
        }

        public static CamposOF GetCamposOF(CantPesadaComponenteOF me)
        {
            var ms = new CamposOF();
            var sql = string.Format(@"
                select 
                 t0.""Estado"",
                 t1.""CantidadPlanificada"",
                 t2.""UnidadMedida""
                from 
                 ""JbpVw_OrdenFabricacion"" t0 inner join
                 ""JbpVw_OrdenFabricacionLinea"" t1 on t1.""IdOrdenFabricacion"" = t0.""Id"" inner join
                 ""JbpVw_Articulos"" t2 on t2.""CodArticulo""=t1.""CodInsumo""
                where
                 t0.""Id""=?
                 and t1.""CodInsumo""=?
            ");
            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0", me.IdOf }, {"@1",me.CodArticulo }
            });
            foreach (DataRow dr in dt.Rows) {
                ms.Estado = dr["Estado"].ToString();
                ms.CantidadPlanificada = bc.GetDouble(dr["CantidadPlanificada"]);
                ms.UnidadMedida = dr["UnidadMedida"].ToString();
            }
            return ms;
        }

        public static BodegasMS GetBodegasConUbicaciones()
        {
            
            var ms = new BodegasMS();
            try
            {
                var sql = @"
                select distinct(""CodBodega"") ""CodBodega"" from ""JbpVw_Bodegas""
                where 
                 ""CodBodega"" not like '%CUAR%'
                order by 1
            ";
                var dt = new BaseCore().GetDataTableByQuery(sql,null);
                foreach (DataRow dr in dt.Rows)
                {
                    ms.Bodegas.Add(dr["CodBodega"].ToString());
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message;
            }
            return ms;
            
        }
        public static BodegasMS GetBodegas(string planta=null)
        {

            var ms = new BodegasMS();
            try
            {
                var sql = @"
                    select 
                        ""CodBodega""
                    from
                        ""JbpVw_Bodegas"" 
                    where 
                        ""CodBodega"" not like '%CUAR%'
                        and ""CodBodega"" not like '%RECH%'
                ";
                if(!string.IsNullOrEmpty(planta))
                {
                    planta = planta.ToLower().Trim();//pifo, puembo
                    sql += string.Format(@" and lower(""Bodega"") like ?");
                }   
                var dt = new BaseCore().GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0", "%"+planta+"%" }
                });
                foreach (DataRow dr in dt.Rows)
                {
                    ms.Bodegas.Add(dr["CodBodega"].ToString());
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message;
            }
            return ms;

        }

        public static ContenidoUbicacionMS GetContenidoUbicacion(string ubicacion)
        {
            var ms = new ContenidoUbicacionMS();
            try
            {
                var sql = string.Format(@"
                select
                 t2.""Lote"",
                 t0.""CodBodega"",
                 t0.""CodArticulo"",
                 t3.""Articulo"",
                 t0.""Cantidad"",
                 t3.""UnidadMedida""
                from ""JbpVw_UbicacionPorLote"" t0 inner join
                 ""JbpVw_Ubicaciones"" t1 on t1.""Id"" = t0.""IdUbicacion"" inner join
                 ""JbpVw_Lotes"" t2 on t0.""IdLote"" = t2.""Id"" inner join
                 ""JbpVw_Articulos"" t3 on t3.""CodArticulo"" = t0.""CodArticulo""
                where
                 t1.""Ubicacion"" like ?
                ");
                var bc = new BaseCore();
                var dt = new BaseCore().GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0","%"+ubicacion }
                });
                
                foreach (DataRow dr in dt.Rows)
                {
                    ms.Items.Add(new ContenidoUbicacionItemMS
                    {
                        Lote= dr["Lote"].ToString(),
                        CodBodega = dr["CodBodega"].ToString(),
                        CodArticulo = dr["CodArticulo"].ToString(),
                        Articulo = dr["Articulo"].ToString(),
                        Cantidad =  bc.GetDecimal(dr["Cantidad"]),
                        UnidadMedida = dr["UnidadMedida"].ToString(),
                    });
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message;
            }
            return ms;
        }

        public static UbicacionesMS GetUbicaciones()
        {
            var ms = new UbicacionesMS();
            try
            {
                var sql = @"
                select
                     distinct(""Ubicacion"") ""Ubicacion""
                    from
                     ""JbpVw_Ubicaciones""
                    where
                     ""CodBodega"" not like '%CUAR%'
                ";
                var dt = new BaseCore().GetDataTableByQuery(sql, null);
                foreach (DataRow dr in dt.Rows)
                {
                    ms.Ubicaciones.Add(dr["Ubicacion"].ToString());
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message;
            }
            return ms;
        }

        public static msDetArticuloPorLote GetDetArticuloQR(string codArticulo, string tipoEtiqueta, string lote = null)
        {
            try
            {
                var esPT = false;
                if (!string.IsNullOrEmpty(codArticulo))
                {
                    var token = codArticulo.Substring(0, 1);
                    esPT = (token == "8");
                }
                // el otro caso es impresa mediante los dispositivos zebra
                var codPoeNoPT = tipoEtiqueta == "digital" ? "FOR-CCQ-079 REV.01 / I-POE-CCQ-033" : "FOR-BPH-009 Rev.02 / I-POE-BPH-001";


                var ms = new msDetArticuloPorLote();
                var sql = @"
                     select 
                      distinct
                      t1.""Id"",
                      t1.""CodArticulo"",
                      t1.""Articulo"",
                      t1.""Lote"",
                      t1.""Estado"",
                      t2.""UnidadMedida"",
                      t1.""LoteProveedor"",
                      t1.""Fabricante"",
                      to_char(t1.""FechaIngreso"", 'yyyy-mm-dd') ""FechaIngreso"",
                      to_char(t1.""FechaRetesteo"", 'yyyy-mm-dd') ""FechaRetest"",
                      t1.""Bultos"",
                      cast(t1.""Observaciones"" as nvarchar(2000)) ""Observaciones""
                ";
                if (!esPT)
                {
                    sql += @" 
                         ,case
                           when t5.""FechaInicioPesaje"" is null then to_char(t1.""FechaFabricacion"", 'yyyy-mm-dd')
                           else to_char(t5.""FechaInicioPesaje"", 'yyyy-mm-dd')
                         end ""FechaFabricacion"",
                         to_char(t1.""FechaVencimiento"", 'yyyy-mm-dd') ""FechaVencimiento"",
                        t3.""Proveedor"",
                        t3.""CondicionAlmacenamiento""
                    ";
                }
                else
                {
                    sql += @"
                        ,case
                           when t5.""FechaInicioPesaje"" is null then to_char(t1.""FechaFabricacion"", 'yyyy-mm')
                           else to_char(t5.""FechaInicioPesaje"", 'yyyy-mm')
                         end ""FechaFabricacion"",
                         to_char(t1.""FechaVencimiento"", 'yyyy-mm') ""FechaVencimiento"",
                      t4.""CondicionAlmacenamiento"" ""CondicionAlmacenamientoPT"", -- desde aqui info de PT
                      t4.""ResponsableEmpaque"",
                      t4.""Cliente"",
                      t4.""Bultos"" ""BultosPT"",
                      t4.""CantProductosPorCaja"" ""CantidadPT"",
                      t4.""CodAsegCalidad"" ""CodPoePT"",
                      t4.""BodegaDestino""
                    ";
                }
                sql += @"
                        from
                     ""JbpVw_Lotes"" t1 inner join
                     ""JbpVw_Articulos"" t2 on t2.""CodArticulo"" = t1.""CodArticulo"" left outer join
                     ""JbpVw_OrdenFabricacion"" t5 on t5.""Lote""=t1.""Lote"" and t5.""CodArticulo""=t1.""CodArticulo""
                     ";
                if (!esPT)
                    sql += @" left outer join ""JbpVw_EtiqAproME_MP"" t3 on t3.""Lote"" = t1.""Lote"" and t3.""CodArticulo"" = t1.""CodArticulo"" ";
                else
                    sql += @" left outer join ""JbpVw_ProductoTerminado"" t4 on t4.""CodArticulo""=t1.""CodArticulo"" and t4.""Lote""=t1.""Lote"" ";
                var hayParametros = false;
                var parametros = new Dictionary<string, object> { };
                if (!string.IsNullOrEmpty(lote) && !string.IsNullOrEmpty(codArticulo))
                {
                    hayParametros = true;
                    sql += string.Format(@" where t1.""Lote"" = ? and t1.""CodArticulo"" = ?");
                    parametros = new Dictionary<string, object> {
                        {"@0", lote }, {"@1",codArticulo }
                    };
                }
                if (!string.IsNullOrEmpty(lote) && string.IsNullOrEmpty(codArticulo)) {
                    hayParametros = true;
                    sql += string.Format(@" where t1.""Lote"" = ?");
                    parametros = new Dictionary<string, object> {
                        {"@0", lote }
                    };
                }
                if (string.IsNullOrEmpty(lote) && !string.IsNullOrEmpty(codArticulo))
                {
                    hayParametros = true;
                    sql += string.Format(@" where t1.""CodArticulo"" = ?");
                    parametros = new Dictionary<string, object> {
                        {"@0",codArticulo }
                    };
                }
                if (esPT)
                    sql += @" and t4.""BodegaDestino"" not in ('EMP1', 'CONTM1', 'BAJ1')"; //para que traiga primero la TS a PT no a contramuestra ni baja
                var bc = new BaseCore();
                if (!hayParametros)
                    parametros = null;
                var dt = bc.GetDataTableByQuery(sql, parametros);

                foreach (DataRow dr in dt.Rows) {
                    var item = new DetArticuloPorLote
                    {
                        Id = dr["Id"].ToString(),
                        CodArticulo = dr["CodArticulo"].ToString(),
                        Articulo = dr["Articulo"].ToString(),
                        Lote = dr["Lote"].ToString(),
                        CodPoe = codPoeNoPT,
                        Estado = dr["Estado"].ToString(),
                        UnidadMedida = dr["UnidadMedida"].ToString(),
                        LoteProveedor = dr["LoteProveedor"].ToString(),
                        LoteFabricante = dr["LoteProveedor"].ToString(), //quitar una vez actualizado el front end
                        Fabricante = dr["Fabricante"].ToString(),
                        FechaIngreso = dr["FechaIngreso"].ToString(),
                        FechaFabricacion = dr["FechaFabricacion"].ToString(),
                        FechaVencimiento = dr["FechaVencimiento"].ToString(),
                        FechaRetest = dr["FechaRetest"].ToString(),
                        Observaciones = dr["Observaciones"].ToString(),
                        EsPT=esPT
                    };
                    if (!esPT)
                    {
                        item.Proveedor = dr["Proveedor"].ToString();
                        item.CondicionAlmacenamiento = dr["CondicionAlmacenamiento"].ToString();
                        item.Bultos = dr["Bultos"].ToString();
                    }
                    else {
                        item.CondicionAlmacenamientoPT = dr["CondicionAlmacenamientoPT"].ToString();
                        item.ResponsableEmpaque = dr["ResponsableEmpaque"].ToString();
                        item.Cliente = dr["Cliente"].ToString();
                        item.Bultos = dr["BultosPT"].ToString();
                        item.CantidadPT = bc.GetInt(dr["CantidadPT"]);
                        item.CodPoePT = dr["CodPoePT"].ToString();
                        item.BodegaDestino = dr["BodegaDestino"].ToString();
                        
                    }
                    ms.Lotes.Add(item);
                }
                return ms;
            }
            catch (Exception e)
            {
                return new msDetArticuloPorLote
                {
                    Error = e.Message
                };
            }
        }

        public static DetArticuloPorLote GetUbicacionesYDetArticuloPorLote(string lote, string codArticulo=null, string tipoEtiqueta = "digital")
        {
            try
            {
                var me = GetDetArticuloQR(codArticulo, tipoEtiqueta, lote);
                if (me != null && me.Lotes.Count > 0)
                {
                    var ms = me.Lotes[0]; //solo se coge el primer registro
                    ms.UbicacionesCantidad = GetUbicacionesCantidadLote(ms.Id);
                    return ms;
                }
                if (!string.IsNullOrEmpty(me.Error)) {
                    return new DetArticuloPorLote
                    {
                        Error = me.Error
                    };
                }
                return new DetArticuloPorLote();//no se encontro ningún registro
            }
            catch (Exception e)
            {
                return new DetArticuloPorLote{
                    Error = e.Message
                };
            }
        }

        private static List<object> GetUbicacionesCantidadLote(string idLote)
        {
            var ms = new List<object>();
            try
            {
                var sql = string.Format(@"
                    select 
                     t3.""CodBodega"",
                     t3.""Cantidad"" ""CantBodega"",
                     t1.""Ubicacion"",
                     t0.""Cantidad"" ""CantUbicacion""
                    from
                     ""JbpVw_CantidadesPorLote"" t3 inner join
                     ""JbpVw_Lotes"" t2 on t2.""Id"" = t3.""IdLote"" left outer join
                     ""JbpVw_UbicacionPorLote"" t0 on
                       t0.""IdLote"" = t3.""IdLote""
                       and t0.""CodArticulo"" = t3.""CodArticulo""
                       and t0.""CodBodega"" = t3.""CodBodega"" left Outer join
                     ""JbpVw_Ubicaciones"" t1 on t1.""Id"" = t0.""IdUbicacion""
                    where
                     t3.""IdLote"" = ?
                     and t3.""Cantidad"" != 0
                     and t0.""Cantidad"" != 0
                ");
                var bc = new BaseCore();
                var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0",idLote }
                });
                foreach (DataRow dr in dt.Rows)
                {
                    ms.Add(
                        new 
                        {
                            CodBodega = dr["CodBodega"].ToString(),
                            CantBodega = bc.GetDecimal(dr["CantBodega"]),
                            Ubicacion = dr["Ubicacion"].ToString(),
                            CantUbicacion = bc.GetDecimal(dr["CantUbicacion"],4)
                        }
                    );
                }
            }
            catch { };
            return ms;
        }

        internal static int GetIdLoteByNameAndCodArticulo(string lote, string codArticulo)
        {
            var sql = string.Format(@"
                select ""Id"" from ""JbpVw_Lotes"" 
                where ""Lote""=? and ""CodArticulo""=?
            ");
            return new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> {
                { "@0", lote },
                { "@1", codArticulo }
            });
        }

        internal static int GetIdUbicacionByName(string ubicacion)
        {
            var sql = string.Format(@"
                select ""Id"" from ""JbpVw_Ubicaciones"" 
                where ""Ubicacion""=?
            ");
            return new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> { { "@0", ubicacion } });
        }

        public static EMProveedorMsg GetEMPorProveedor(string codProveedor)
        {
            var ms = new EMProveedorMsg();
            try
            {
                var sql = String.Format(@"
                    select
                     t1.""DocNum"",
                     t2.""CodArticulo"",
                     t4.""Articulo"",
                     t2.""Cantidad"",
                     t4.""UnidadMedida"",
                     t3.""Fabricante"",
                     t3.""LoteProveedor"",
                     ""JbFn_GetCodPoePorEstadoLote""(t3.""Estado"") ""CodPoe"",
                     t3.""Lote"",
                     t3.""Bultos"",
                     to_char(t3.""FechaIngreso"", 'yyyy-mm-dd') ""FechaIngreso"",
                     to_char(t3.""FechaFabricacion"", 'yyyy-mm-dd') ""FechaFabricacion"",
                     to_char(t3.""FechaVencimiento"", 'yyyy-mm-dd') ""FechaVencimiento"",
                     to_char(t3.""FechaRetesteo"", 'yyyy-mm-dd') ""FechaRetesteo""
                    from
                     ""JbpVw_EntradaMercanciaLinea"" t0 inner join
                     ""JbpVw_EntradaMercancia"" t1 on t1.""Id"" = t0.""IdEntradaMercancia"" inner join
                     ""JbpVw_OperacionesLote"" t2 on t2.""IdDocBase"" = t1.""Id""
                         and t2.""BaseType"" = t1.""IdTipoDocumento""
                         and t2.""CodArticulo"" = t0.""CodArticulo"" inner join
                     ""JbpVw_Lotes"" t3 on t2.""Lote"" = t3.""Lote"" inner join
                     ""JbpVw_Articulos"" t4 on t4.""CodArticulo"" = t2.""CodArticulo""
                    where
                     t1.""IdProveedor"" = ?
                     and t1.""Cancelado"" = 'N'
                     and t3.""Id"" in (--solo las entradas de mercancia que tengan lotes con stock
                         select
                          distinct(""IdLote"")
                         from
                          ""JbpVw_UbicacionPorLote""
                         where ""Cantidad"" > 0
                     )
                    order by
                     t1.""DocNum"" desc
                                    ");
                var bc = new BaseCore();
                var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0",codProveedor }
                });
                foreach (DataRow dr in dt.Rows) {
                    ms.EntradasMercancia.Add(
                        new EntradaMercanciaQRMsg
                        {
                            DocNum = dr["DocNum"].ToString(),
                            CodArticulo = dr["CodArticulo"].ToString(),
                            Articulo = dr["Articulo"].ToString(),
                            Cantidad = bc.GetDecimal(dr["Cantidad"],4),
                            UnidadMedida = dr["UnidadMedida"].ToString(),
                            Fabricante = dr["Fabricante"].ToString(),
                            Lote = dr["Lote"].ToString(),
                            CodPoe = dr["CodPoe"].ToString(),
                            LoteFabricante = dr["LoteProveedor"].ToString(),
                            Bultos = bc.GetInt(dr["Bultos"]),
                            FechaIngreso = dr["FechaIngreso"].ToString(),
                            FechaFabricacion = dr["FechaFabricacion"].ToString(),
                            FechaVencimiento = dr["FechaVencimiento"].ToString(),
                            FechaRetest = dr["FechaRetesteo"].ToString(),
                        }
                    ); ;
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message;
            }
            return ms;
        }

        
        public static PedidosPorProveedorMsg GetPedidosPorProveedor(string codProveedor)
        {
            var ms = new PedidosPorProveedorMsg();
            try
            {
                var sql = String.Format(@"
                    select 
                     t1.""Id"",
                     t1.""CodProveedor"",
                     t1.""DocNum"" ""NumPedido"",
                     to_char(t1.""Fecha"", 'yyyy-mm-dd')  ""FechaPedido"",
                     t0.""LineNum"",
                     t0.""CodArticulo"",
                     t0.""Articulo"",
                     round(t0.""Cantidad"", 4) ""CantidadPedido"",
                     t5.""UnidadMedida"",
                     t5.""TipoArticuloAbreviado"",
                     sum(ifnull(t3.""Cantidad"", 0)) ""CantidadEntregada""

                    from
                     ""JbpVw_PedidosLinea"" t0 inner join
                     ""JbpVw_Articulos"" t5 on t5.""CodArticulo"" = t0.""CodArticulo"" inner join
                     ""JbpVw_Pedidos"" t1 on t1.""Id"" = t0.""IdPedido"" left outer join
                     ""JbpVw_EntradaMercanciaLinea"" t3 on t3.""BaseEntry"" = t0.""IdPedido"" and t3.""BaseLine"" = t0.""LineNum"" and t3.""CodArticulo"" = t0.""CodArticulo"" left outer join
                     ""JbpVw_EntradaMercancia"" t4 on t4.""Id"" = t3.""IdEntradaMercancia""
                    where
                     t1.""CodProveedor"" = ?
                     and lower(t1.""Estado"") like '%abierto%'
                     and t0.""LineStatus"" = 'O'--lineas abiertas
                     and(t4.""Cancelado"" is null or t4.""Cancelado"" <> 'Y')
                    group by
                     t1.""Id"",
                     t1.""CodProveedor"",
                     t1.""DocNum"",
                     to_char(t1.""Fecha"", 'yyyy-mm-dd'),
                     t0.""LineNum"",
                     t0.""CodArticulo"",
                     t0.""Articulo"",
                     round(t0.""Cantidad"", 4),
                     t5.""UnidadMedida"",
                     t5.""TipoArticuloAbreviado""
                    order by t1.""DocNum"" desc
                ");
                var bc = new BaseCore();
                var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0",codProveedor }
                });
                var numPedidoAnterior = "";
                var pedido = new PedidoMsg();
                foreach (DataRow dr in dt.Rows) {
                    var numPedido = dr["NumPedido"].ToString();
                    if (numPedidoAnterior != numPedido) { //Un nuevo Pedido
                        pedido = new PedidoMsg
                        {
                            DocNumOrigen = dr["NumPedido"].ToString(),
                            IdDocOrigen = dr["Id"].ToString(),
                            CodProveedor = dr["CodProveedor"].ToString(),
                            Fecha = dr["FechaPedido"].ToString()
                        };
                        ms.Pedidos.Add(pedido);
                    }
                    var linea = new PedidoLineaMsg{
                        LineNum = bc.GetInt(dr["LineNum"]),
                        CodArticulo = dr["CodArticulo"].ToString(),
                        Articulo = dr["Articulo"].ToString(),
                        CantidadPedido = bc.GetDecimal(dr["CantidadPedido"],4),
                        CantidadEntregada = bc.GetDecimal(dr["CantidadEntregada"],4),
                        UnidadMedida = dr["UnidadMedida"].ToString(),
                        EsMateriaPrima = dr["TipoArticuloAbreviado"].ToString()=="MP"
                    };
                    linea.CantidadPendiente = linea.CantidadPedido - linea.CantidadEntregada;
                    pedido.Lineas.Add(linea);
                    numPedidoAnterior = pedido.DocNumOrigen;
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message+ e.StackTrace;
            }
            return ms;
        }
        public static object GetDetalleLoteEnPesaje(InfoLotePesajeMe me)
        {
            try
            {
                string ubicacionPesaje = TransferenciaStockBussiness.GetUbicacionPesajeFromBodegaMat(me.CodBodegaMat);
                var sql = string.Format(@"
                select 
                 t0.""Cantidad"",
                 t0.""IdLote"",
                 t0.""IdUbicacion"",
                 t1.""Lote"",
                 t0.""CodArticulo"",
                 t1.""Articulo""
                from 
                 ""JbpVw_UbicacionPorLote"" t0 inner join
                 ""JbpVw_Lotes"" t1 on t1.""Id""=t0.""IdLote"" inner join
                 ""JbpVw_Ubicaciones"" t2 on t2.""Id""=t0.""IdUbicacion""
                where
                 t1.""Lote""=?
                 and t2.""Ubicacion""=?
            ");
                var bc = new BaseCore();
                var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                    {"@0",me.Lote }, {"@1","MAT1-PSJ1" }
                });
                if (dt != null && dt.Rows.Count > 0)
                {
                    var lote = dt.Rows[0]["Lote"].ToString();
                    var matrix = GetUbicacionOriginalMatYNumOf(lote);
                    var ms = new
                    {
                        UbicacionPesaje = ubicacionPesaje,
                        Cantidad = bc.GetDecimal(dt.Rows[0]["Cantidad"], 4),
                        IdLote = dt.Rows[0]["IdLote"].ToString(),
                        IdUbicacion = dt.Rows[0]["IdUbicacion"].ToString(),
                        Lote = lote,
                        CodArticulo = dt.Rows[0]["CodArticulo"].ToString(),
                        Articulo = dt.Rows[0]["Articulo"].ToString(),
                        UbicacionMATOriginal = matrix.UbicacionMatOriginal,
                        DocNumOf = matrix.DocNumOf
                    };
                    return ms;
                }
                return null;
            }
            catch (Exception e) {
                return new { error = e.Message };
            }   
        }

        private static AsociadosLotesPesajeMsg GetUbicacionOriginalMatYNumOf(string lote)
        {
            var sql = string.Format(@"
                select 
                 top 1
                 T0.DOC_NUM_OF,
                 T1.UBICACION_DESDE 
                from 
                 JB_LOTES_PESAJE T0 inner join 
                 JB_MOVIMIENTOS_LOTE_PESAJE T1 on T1.ID_LOTE_PESAJE=T0.ID
                WHERE
                 T0.LOTE=?
                 AND T0.FINALIZADO='Y'
                 AND UBICACION_HASTA LIKE '%PSJ%'
                ORDER BY
                 FECHA DESC
            ");
            var bc=new BaseCore();
            var dt=bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0",lote }
            });
            if (dt.Rows.Count == 0)
                throw new Exception($"No se podido determinar la ubicación original del lote {lote} antes de enviarlo a pesaje. Lo mas probable es que todavía no se haya fraccionado!!");    
            
            var dr = dt.Rows[0];
            return new AsociadosLotesPesajeMsg
            {
                DocNumOf = bc.GetInt(dr["DOC_NUM_OF"]),
                UbicacionMatOriginal = dr["UBICACION_DESDE"].ToString()
            };
        }

        public static string GetUbicacionPesaje(string codBodega)
        {
            if (!string.IsNullOrEmpty(codBodega)) {
                switch (codBodega) {
                    case "MAT1":
                        return "MAT1-PSJ1";
                    case "MAT2":
                        return "MAT2-PSJ2";
                }
            }
            return null;
        }
    }

    public class FactReservaMsg
    {
        public string DocNumOrigen { get; set; }
        public string Fecha { get; set; }
        public string CodProveedor { get; internal set; }
        public string IdDocOrigen { get; internal set; }

        public List<object> Lineas;
    }

    internal class DetalleMsg
    {
        public string docNum { get; set; }
        public string fecha { get; set; }
        public string codArticulo { get; set; }
        public string articulo { get; set; }
        public decimal pedido { get; set; }
        public decimal pendiente { get; set; }
        public string unidadMedida { get; set; }
        public string codProveedor { get; internal set; }
        public string id { get; internal set; }
        public int LineNum { get; internal set; }
    }
}
