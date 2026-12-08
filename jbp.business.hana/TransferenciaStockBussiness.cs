using jbp.msg.sap;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using jbp.core.sapDiApi;
using System.Threading;
using TechTools.Core.Hana;
using System.Data;
using jbp.msg;
using System.Security.Policy;
using System.Runtime.CompilerServices;
using TechTools.Utils;
using TechTools.Net;
using System.Net;

namespace jbp.business.hana
{
    public class TransferenciaStockBussiness:BaseBusiness
    {
        public static readonly object control = new object();
        public static SapTransferenciaStock sapTransferenciaStock = new SapTransferenciaStock();


        #region Desde solicitud de transferencia

        public static List<TsBodegaMsg> Map(ComponenteMsg me, string responsable, string ubicacionPesaje) { 
            var ms = new List<TsBodegaMsg>();
            me.Lotes.ForEach(lote => { 
                var obj=new TsBodegaMsg();
                obj.Responsable = responsable;
                obj.CodArticulo = me.CodArticulo;
                obj.Lote = lote.Lote;
                obj.ClientId = me.ClientId;
                lote.Ubicaciones.ForEach(ubicacion => {
                    obj.movimientos.Add(new MovimientoTsMsg { 
                        Cantidad=ubicacion.Cantidad,
                        CodBodegaDesde = me.BodegaOrigen,
                        UbicacionDesde = ubicacion.Ubicacion,
                        CodBodegaHasta = me.BodegaOrigen, //es la misma bodega de MP
                        UbicacionHasta = ubicacionPesaje
                    });
                });
                ms.Add(obj);
            });
            return ms;
        }
        public static string GetUbicacionPesajeFromBodegaMat(string codBodegaMat) {
            switch (codBodegaMat) { 
                case "MAT1":
                    return "MAT1-PSJ1";
                case "MAT2":
                    return "MAT2-PSJ2";
            }

            return null;
        }
        public static DocSapInsertadoMsg TransferFromPicking(TsFromPickingME me) {
            try
            {
                var ms = new DocSapInsertadoMsg();
                //se hace una transferencia de la ubicación origen a la ubicación de pesaje
                var ubicacionPesaje = GetUbicacionPesajeFromBodegaMat(me.CodBodegaMat);
                if(ubicacionPesaje == null)
                    throw new Exception("No se ha podido determinar la ubicación de pesaje para la bodega de MAT: " + me.CodBodegaMat);
                me.Componentes.ForEach(c =>
                {
                    SendMessageToClient(c.ClientId, "Procesando componente: " + c.CodArticulo, eMessageType.Warning);
                    var lotesConUbicaciones = Map(c, me.Responsable, ubicacionPesaje);
                    lotesConUbicaciones.ForEach(loteConUbicacion => { 
                        SendMessageToClient(c.ClientId, $"Procesando lote: {loteConUbicacion.Lote}" , eMessageType.Warning);
                        
                        //controlar si ya se realizaron las transferencias en el log
                        var idLotePesaje = GetIdLotePesaje(loteConUbicacion.Lote, loteConUbicacion.CodArticulo, me.NumOF);
                        if (idLotePesaje > 0)
                        {
                            var msg = $"El lote {loteConUbicacion.Lote} del artículo {loteConUbicacion.CodArticulo} ya fue transferido previamente para la OF {me.NumOF}";
                            SendMessageToClient(c.ClientId, msg, eMessageType.Warning);
                            ms.Error = msg;
                            return;
                        }

                        // Aseguramos conexión a SAP y bloqueamos concurrencia para la transacción
                        ConectarASap(c.ClientId, sapTransferenciaStock);
                        Monitor.Enter(control);
                        try
                        {
                            // 1. Iniciamos transacción global en SAP
                            sapTransferenciaStock.StartTransaction();
                            
                            var loteMS = TransferToUbicaciones(loteConUbicacion);
                            loteConUbicacion.DocNumTS = loteMS.DocNum; 
                            
                            if (!string.IsNullOrEmpty(loteMS.Error))
                            {
                                sapTransferenciaStock.RollBackTransaction();
                                SendMessageToClient(c.ClientId, $"Error: {loteMS.Error}", eMessageType.Error);
                                ms.Error = loteMS.Error; //asigno el error al mensaje de respuesta
                            }
                            else 
                            {
                                SetLogLotesPesaje(loteConUbicacion, me);
                                
                                // 2. Si tanto SAP como BD tuvieron éxito, hacemos Commit de SAP
                                sapTransferenciaStock.CommitTransaction();
                                
                                // 3. Como estamos en transacción, el DocNum no existe en la BD antes del commit.
                                // Lo obtenemos ahora que el registro ya es visible en la Base de Datos.
                                if (loteMS.DocNum == 0 && !string.IsNullOrEmpty(loteMS.Id)){
                                    loteMS.DocNum = GetDocNumBYId(loteMS.Id);
                                    loteConUbicacion.DocNumTS = loteMS.DocNum;
                                    
                                    // Actualizamos el registro de movimientos que se insertó con DocNum=0
                                    var insertedIdLotePesaje = GetIdLotePesaje(loteConUbicacion.Lote, loteConUbicacion.CodArticulo, me.NumOF);
                                    if (insertedIdLotePesaje > 0 && loteMS.DocNum > 0){
                                        var sqlUpdate = "update JB_MOVIMIENTOS_LOTE_PESAJE set DOC_NUM_TS = ? where ID_LOTE_PESAJE = ?";
                                        new BaseCore().Execute(sqlUpdate, new Dictionary<string, object> { { "@0", loteMS.DocNum }, { "@1", insertedIdLotePesaje } });
                                    }
                                }
                                
                                var msg = $"Se transfirió satisfactoriamente con TS Nro:{loteMS.DocNum}";
                                loteConUbicacion.movimientos.ForEach(m => {
                                    msg += $"{m.Cantidad} de {m.UbicacionDesde} a {m.UbicacionHasta} ";
                                } );
                                SendMessageToClient(c.ClientId, msg, eMessageType.Success);
                                ms.DocNum = loteMS.DocNum; //asigno el doc num de la ultima transferencia
                                ms.Id = loteMS.Id;
                            }
                        }
                        catch (Exception ex)
                        {
                            // En caso de cualquier error (incluyendo los de SQL en SetLogLotesPesaje), se revierte SAP
                            sapTransferenciaStock.RollBackTransaction();
                            SendMessageToClient(c.ClientId, $"Error crítico en transacción: {ex.Message}", eMessageType.Error);
                            ms.Error = ex.Message;
                        }
                        finally
                        {
                            Monitor.Exit(control);
                        }
                    });
                });
                return ms;
            }
            catch (Exception e)
            {
                SendMessageToClient(me.ClientId, e.Message, eMessageType.Error);
                return new DocSapInsertadoMsg { Error = e.Message };
            }
        }

        private static void SetLogLotesPesaje(TsBodegaMsg loteConUbicacion, TsFromPickingME me)
        {
            double cant = 0;
            loteConUbicacion.movimientos.ForEach(m => cant += m.Cantidad);
            SetCabeceraLogLotesPesaje(loteConUbicacion.Lote, loteConUbicacion.CodArticulo, me.Id, cant, me.NumOF);
            var movimientos = TransferenciaStockMsg.Map(loteConUbicacion, me.NumOF);
            movimientos.ForEach(m => {
                SetLogMovimientoPesaje(m, "Picking");
            });
        }
        private static void SetCabeceraLogLotesPesaje(string lote, string codArticulo, int idSt, double cantAbiertaInsumo, int docNumOf) {
            var sql = string.Format(@"
                insert into JB_LOTES_PESAJE(LOTE, COD_ARTICULO, ID_ST, CANTIDAD, DOC_NUM_OF, FINALIZADO)
                values(?,?, ?, ?, ?, 'N')
            ");
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", lote },
                {"@1", codArticulo },
                {"@2",idSt },
                {"@3", cantAbiertaInsumo.ToString().Replace(',', '.') },
                {"@4",docNumOf }
            });
        }

        private static void SetLogMovimientoPesaje(MovimientoPesajeMsg me, string TIPO_TRANSFERENCIA = null) {
            
            me.IdLotePesaje = GetIdLotePesaje(me.Lote, me.CodArticulo, me.DocNumOf);
            //cuando se trata de una of en la que no se hizo el picking del componente porque 
            //previamente ya se mando el bulto de dicho insumo en otra orden se inserta una nueva cabecera
            if (me.IdLotePesaje == 0)
            {
                var obj=GetIdStYCantAbiertaInsumo(me.DocNumOf, me.CodArticulo);
                SetCabeceraLogLotesPesaje(me.Lote, me.CodArticulo, obj.IdSt, obj.CantAbiertaInsumo, me.DocNumOf);
                var bc = new BaseCore();
                var strIdLotePsj=bc.GetScalarByQuery("select max(ID) from JB_LOTES_PESAJE",null);
                me.IdLotePesaje = bc.GetInt(strIdLotePsj);

            }
            var sql = @"
                insert into JB_MOVIMIENTOS_LOTE_PESAJE(ID_LOTE_PESAJE, DOC_NUM_TS, CANTIDAD, UBICACION_DESDE, UBICACION_HASTA, TIPO_TRANSFERENCIA, DIF_TOLERANCIA, CANT_FRACCIONADA)
                values(?, ?, ?, ?, ?, ?, ?, ?)
            ";
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", me.IdLotePesaje },
                {"@1", me.DocNumTs },
                {"@2", me.Cantidad.ToString().Replace(',','.') },
                {"@3", me.UbicacionDesde },
                {"@4", me.UbicacionHasta },
                {"@5", (object)TIPO_TRANSFERENCIA ?? DBNull.Value },
                {"@6", Math.Round(me.DifTolerancia, 6).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) },
                {"@7", Math.Round(me.CantFraccionada, 6).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture) }
            });
        }
        public class IdStYCant
        {
            public int IdSt { get; internal set; }
            public double CantAbiertaInsumo { get; internal set; }
        }
        public static IdStYCant GetIdStYCantAbiertaInsumo(int docNumOf, string codArticulo) {
            var sql = string.Format(@"
            select
             t1.""Id"",
             t0.""CantidadAbierta""
            from ""JbpVw_SolicitudTrasladoLinea"" t0 inner join
             ""JbpVw_SolicitudTraslado"" t1 on t1.""Id""=t0.""IdSolicitudTraslado""
            where
             t1.""DocNumOrdenFabricacion""=?
             and t0.""CodArticulo""=?
            ");
            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0", docNumOf }, {"@1",codArticulo }
            });
            if (dt != null && dt.Rows.Count > 0) {
                return new IdStYCant
                {
                    IdSt = bc.GetInt(dt.Rows[0]["Id"]),
                    CantAbiertaInsumo = bc.GetDouble(dt.Rows[0]["CantidadAbierta"])
                };
            }
            return null;
        }

        private static int GetIdLotePesaje(string lote, string codArticulo, int docNumOf) {
            var sql = string.Format(@"
                select top 1 ID from JB_LOTES_PESAJE
                where LOTE=? and COD_ARTICULO=? and DOC_NUM_OF=?"
            );
            return new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> { 
                { "@0", lote },
                { "@1", codArticulo },
                { "@2", docNumOf }
            });
        }


        private static DocSapInsertadoMsg ProcessTSFromST(TsFromPickingME me, int numIntentos = 0, bool esHijo = false, SapTransferenciaStock sapTs = null)
        {
            /*
             esHijo = true -> se llama a esta función de manera recursiva cuando se encuentran otras reservas
                              del mismo componente
             */
            var msg = "";
            if (numIntentos > 3)
            {
                msg = "Se ha superado el número de intentos para conectar a SAP";
                SendMessageToClient(me.ClientId, msg, eMessageType.Error);
                throw new Exception(msg);
            }
            var idProceso = Thread.CurrentThread.ManagedThreadId+" OF:"+me.NumOF;
            SendMessageToClient(me.ClientId, "Entrado proceso: " + idProceso, eMessageType.Success);
            //semaforo.WaitAsync();
            var ms = new DocSapInsertadoMsg();
            if (sapTs == null)
                sapTs = new SapTransferenciaStock();
            try
            {
                ConectarASap(me.ClientId, sapTs);
                if (!esHijo)
                {
                    sapTs.StartTransaction();
                }
                var esStDePesaje = false;
                //por cada lote se envía un registro de componente
                me.Componentes.ForEach(c =>
                {
                    if (!esHijo)
                    {
                        msg = string.Format("Iniciando Transacción componente {0} de la OF {1}", c.CodArticulo, me.NumOF);
                        SendMessageToClient(me.ClientId, msg, eMessageType.Success);
                    }
                    /*
                        Cuando se transfiere a pesaje se pasa el bulto completo no solo la cantidad reservada por la OF
                        - Puede ser que del mismo bulto ya estén reservadas cantidades para otras OFs en otras STs
                        - Se transfiere la totalidad requerida menos las reservas de las otras ST
                        - Luego se llama a esta misma función para transferir el saldo de las otras STs

                    Para que se mantengan las reservas de lotes se generan nuevas STs de PSJ->PROD
                        */
                    if (c.BodegaDestino.ToUpper().Contains("PSJ"))
                        esStDePesaje = true;
                    c.Lotes.ForEach(lote =>
                    {
                        if (!esHijo)
                        {
                            var msg2 = string.Format("Procesando lote {0}, cant enviada: {1}; cant. Reservada: {2}", lote.Lote, lote.CantidadEnviada, lote.CantidadReservada);
                            SendMessageToClient(me.ClientId, msg2, eMessageType.Warning);
                        }
                        lote.Ubicaciones.ForEach(u =>
                        {
                            u.IdUbicacion = BodegaBusiness.GetIdUbicacionByName(u.Ubicacion);
                        });
                        if (c.CantidadEnviada > c.CantidadRequerida)
                        {
                            //se libera el semáforo ya que "procesarReservasOtrasOF" llama a esta misma función (ProcessTSFromST)
                            procesarReservasOtrasOF(me, c, lote, sapTs);
                        }
                    });
                });
                me.Comentario = "ApiPesaje (Responsable: " + me.Responsable + " )";
                if (me.NumOF>0)
                    msg = string.Format("Creando TS para OF:{0} de {1}->{2}", me.NumOF, me.BodegaOrigen, me.BodegaDestino);
                else
                    msg = string.Format("Creando TS de {0}->{1}", me.BodegaOrigen, me.BodegaDestino);
                SendMessageToClient(me.ClientId, msg);

                //se hace la TS con la DiApi, hay que tener en cuenta que no soporta concurrencia
                ms = HacerTSConDiAPI(100,me, sapTs);

                if (ms != null && !string.IsNullOrEmpty(ms.Error))
                {
                    throw new Exception(ms.Error);
                }
                else
                {
                    msg = string.Format("Se creo la TS con ID: {0}", ms.Id);
                    SendMessageToClient(me.ClientId, msg);
                }
                /*
                    Hasta que se haga el fraccionamiento necesitamos volver a reservar los lotes creando otras ST para reemplazar 
                    las que eran de MAT->PROD por PSJ->PROD
                    */
                if (esStDePesaje || esHijo)
                {
                    //sapTransferenciaStock se pasa como transferencia para la transaccion y para no hacer dos conexiones a la bdd
                    ReservarLotesComponentes(me, sapTs);
                }
                if (!esHijo)
                { //solo la transaccion inicial hace el commit
                    SendMessageToClient(me.ClientId, "Haciendo Commit (Finalizando transacción toma aprox 60seg por componente x favor espere)...", eMessageType.Warning);
                    sapTs.CommitTransaction();
                    SendMessageToClient(me.ClientId, "(Commit) Transacción Finalizada!", eMessageType.Success);
                }
                
                
            }
            catch (Exception e)
            {
                numIntentos = ManejarError(me, numIntentos, esHijo, ms, e);
            }
            finally
            {
                SendMessageToClient(me.ClientId, "Saliendo proceso: " + idProceso, eMessageType.Success);
            }
            return ms;
        }

        public static readonly object _objTsFromSt = new object();
        private static DocSapInsertadoMsg HacerTSConDiAPI(int intentosTope, TsFromPickingME me, SapTransferenciaStock sapTs)
        {
            // para manejar concurrencia en esta función
            var ms=new DocSapInsertadoMsg();
            bool lockAdquirido = false;
            var numIntento=0;
            while (numIntento < intentosTope && !lockAdquirido)
            {
                
                lockAdquirido = Monitor.TryEnter(_objTsFromSt, 5000); // espera 5 segundos por si se está insertando otro registro
                if (!lockAdquirido)
                {
                    numIntento++;
                    SendMessageToClient(me.ClientId, $"Intentando Transferir por {numIntento} vez(ces), en espera que se desocupe SAP", eMessageType.Warning);
                    // Opcional: registrar intento fallido o esperar un poco antes del siguiente intento
                    Thread.Sleep(100); // pequeña pausa entre intentos
                }
            }

            if (lockAdquirido)
            {
                try
                {
                    ms = sapTs.AddFromSt(me);
                }
                finally
                {
                    Monitor.Exit(_objTsFromSt);
                    
                }
            }
            else
            {
                var msg=$"No se pudo adquirir el lock después de {numIntento} intentos.";
                SendMessageToClient(me.ClientId, msg, eMessageType.Error);
                return new DocSapInsertadoMsg { Error = msg };
            }
            return ms;
        }


        //sistema balanzas espinoza paez
        private static bool ConectarASAP(int numMaximoIntentos, out string errorDetalle) {
            errorDetalle = "";
            var numIntentos = 0;
            while (numIntentos < numMaximoIntentos)
            {
                numIntentos++;
                if (sapTransferenciaStock == null)
                    sapTransferenciaStock = new SapTransferenciaStock();
                try
                {
                    if (!sapTransferenciaStock.IsConected())
                    {
                        sapTransferenciaStock.Connect();//se conecta a sap
                        if (sapTransferenciaStock.IsConected())
                            return true;

                        errorDetalle = sapTransferenciaStock.GetLastErrorDescription();
                    }
                    else
                    {
                        return true;
                    }
                    sapTransferenciaStock = null;
                }
                catch (Exception e)
                {
                    errorDetalle = e.Message;
                    sapTransferenciaStock = null;
                }
            }
            if (string.IsNullOrWhiteSpace(errorDetalle))
                errorDetalle = "No se pudo establecer conexión con SAP (error desconocido).";
            return false;
        }
        public static DocSapInsertadoMsg TransferFromBalanzas(TsBalanzasMsg me)
        {
            var ubicacionPesaje = GetUbicacionPesajeFromIpBalanza(me.IpBalanza);
            var ms = new DocSapInsertadoMsg();
            try
            {
                if (me == null || me.DocNumOF == 0)
                    throw new Exception("No se ha pasado como parámetro en número de orden de fabricación 'DocNumOF'");
                Monitor.Enter(control);
                var numIntentosConexion = 3;
                string errorConexion = "";
                if (!ConectarASAP(numIntentosConexion, out errorConexion))
                    throw new Exception("Ha sido imposible conectar sap despues de " + numIntentosConexion + ". Detalle: " + errorConexion);
                
                // Si la cantidad pesada en la balanza para un lote es mayor a la requerida para ESE lote en la OF
                // colocar la cantidad requerida del lote (porq las balanzas pueden mandar un valor + o - por tolerancia)
                if (me.Lineas == null || me.Lineas.Count == 0)
                    throw new Exception($"No se han enviado componentes a transferir para la OF {me.DocNumOF}.");

                me.Lineas.ForEach(line =>{
                    var compOFMsg = OrdenFabricacionBusiness.GetComponentesAPesarOfByDocNum(me.DocNumOF, line.CodArticulo);
                    if (compOFMsg == null || compOFMsg.Componentes == null || compOFMsg.Componentes.Count == 0)
                        throw new Exception($"El componente {line.CodArticulo} de la OF {me.DocNumOF} no se encuentra pendiente o disponible en la ubicación de pesaje para ser transferido.");

                    var compOF = compOFMsg.Componentes[0];
                    foreach (var lote in line.Lotes){
                        lote.U_jb_cant_fraccionada_pesaje = (double)lote.Cantidad;      //catidad pesada en la balanza
                        var loteOF = compOF.CantidadesPorLote.FirstOrDefault(l => l.Lote == lote.Lote);
                        if (loteOF == null)
                            throw new Exception($"El lote {lote.Lote} del componente {line.CodArticulo} no se encuentra reservado o disponible en pesaje para la OF {me.DocNumOF}.");

                        if (lote.Cantidad > (double)loteOF.Cantidad){
                            lote.U_jb_dif_tolerancia = Math.Round((double)lote.Cantidad - (double)loteOF.Cantidad, 6); //diferencia entre lo pesado y lo requerido por el lote en la OF
                            lote.Cantidad = (double)loteOF.Cantidad;                      //cantidad a enviar segun la OF
                        }
                    }
                });

                SetCantidadPesadaByTS(me);
                SetAsociadosSTEnComponentes(me);
                var newMe = Map(me, ubicacionPesaje);
                ms = sapTransferenciaStock.AddFromSt(newMe);
                
                if (string.IsNullOrEmpty(ms.Error))
                {
                    ms.DocNum = GetDocNumBYId(ms.Id);
                    var movimientos = TransferenciaStockMsg.Map(newMe, me.DocNumOF, ms.DocNum);
                    movimientos.ForEach(m => {
                        SetLogMovimientoPesaje(m, "Fraccionamiento");
                    });
                    realizarAjuste(me, ubicacionPesaje, ms.DocNum);
                    FinalizarLogPesaje(me);
                    CheckAllInsumosPesados(me.DocNumOF); //verifica si todos los componentes fueron pesados
                }
                else
                {
                    SetCantidadPesadaByTS(me, true); //rollback
                    if (ms.Error.Contains("(-5002)"))
                        ms.Error += " La materia prima a fraccionarse no ha sido movida en SAP a Pesaje!!";
                }
            }
            catch (Exception e)
            {
                ms.Error = e.Message;
            }
            finally {
                Monitor.Exit(control);
            }
            return ms;
        }

        // Desde la balanza física llega 1 artículo por transferencia (el recorrido soporta 1 o más líneas/lotes).
        // Transfiere a PROD el excedente por tolerancia (U_jb_dif_tolerancia), ingresando primero a pesaje solo el faltante si es necesario.
        public static void realizarAjuste(TsBalanzasMsg me, string ubicacionPesaje, int docNumTs){
            var sql = @"
            SELECT
                T0.""WhsCode""                                        AS ""CodBodega"",
                T1.""Id""                                             AS ""IdUbicacion"",
                T0.""OnHandQty""                                      AS ""Cantidad"",
                IFNULL(Q.""Quantity"" - IFNULL(Q.""CommitQty"", 0), 0)  AS ""CantidadLibre""
            FROM ""OBBQ"" T0
            INNER JOIN ""JbpVw_Ubicaciones"" T1
                ON T1.""Id"" = T0.""BinAbs""
            INNER JOIN ""JbpVw_Lotes"" T2
                ON T2.""Id"" = T0.""SnBMDAbs""
            INNER JOIN ""OBTN"" N
                ON N.""AbsEntry"" = T0.""SnBMDAbs""
            INNER JOIN ""OBTQ"" Q
                ON Q.""ItemCode"" = T0.""ItemCode""
            AND Q.""WhsCode"" = T0.""WhsCode""
            AND Q.""SysNumber"" = N.""SysNumber""
            WHERE
                T2.""Lote"" = ?
                AND T0.""ItemCode"" = ?
                AND T1.""Ubicacion"" = ?
            ";

            var bc = new BaseCore();
            me.Lineas.ForEach(linea =>{
                linea.Lotes.ForEach(lote =>{
                    try{
                        var difTolerancia = Math.Round(lote.U_jb_dif_tolerancia, 6);
                        // Si no hubo excedente de tolerancia, no hay nada que ajustar ni transferir en SAP
                        if (difTolerancia <= 0)
                            return;

                        // Consultar stock físico en pesaje y disponible sin asignar en bodega para este lote
                        var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                            { "@0", lote.Lote },
                            { "@1", linea.CodArticulo },
                            { "@2", ubicacionPesaje }
                        });

                        var hayRegistro = dt != null && dt.Rows.Count > 0;
                        // envia desde la bodega, aqui a futuro puede enviar desde MAT1 O MAT2
                        var codBodegaDesde = hayRegistro ? dt.Rows[0]["CodBodega"].ToString() : me.CodBodegaDesde;
                        var idUbicacionPesaje = hayRegistro ? bc.GetInt(dt.Rows[0]["IdUbicacion"]) : BodegaBusiness.GetIdUbicacionByName(ubicacionPesaje);
                        var cantidadEnPesaje = hayRegistro ? bc.GetDouble(dt.Rows[0]["Cantidad"]) : 0;
                        var cantidadLibre = hayRegistro ? bc.GetDouble(dt.Rows[0]["CantidadLibre"]) : 0;

                        // Tope real que ya se puede transferir desde pesaje sin error 10001152 ni sacar de perchas
                        var disponibleTransferible = Math.Max(0, Math.Min(cantidadEnPesaje, cantidadLibre));
                        // Faltante exacto a ingresar en pesaje para completar difTolerancia
                        var cantidadEntrada = Math.Round(difTolerancia - disponibleTransferible, 6);

                        // Paso 1: Si el disponible en pesaje no cubre difTolerancia, hacer Entrada de Mercancías (OIGN) en ubicacionPesaje solo por el faltante
                        if (cantidadEntrada > 0){
                            var entradaMsg = new EntradaAjustePesajeMsg{
                                Comments = docNumTs.ToString(),
                                DocumentLines = new List<EntradaAjusteLineaMsg>{
                                    new EntradaAjusteLineaMsg{
                                        ItemCode = linea.CodArticulo,
                                        WarehouseCode = codBodegaDesde,
                                        BinAbsEntry = idUbicacionPesaje,
                                        BatchNumbers = new List<EntradaAjusteLoteMsg>{
                                            new EntradaAjusteLoteMsg{
                                                BatchNumber = lote.Lote,
                                                Quantity = cantidadEntrada
                                            }
                                        }
                                    }
                                }
                            };

                            var respEntrada = EntradaMercanciaBussiness.IngresoPorAjustePesaje(entradaMsg, me.DocNumOF);
                            if (respEntrada == null || !string.IsNullOrEmpty(respEntrada.Error)){
                                LogErrorCorreo(me.DocNumOF, $"Error en entrada de mercancía para ajuste del lote {lote.Lote} ({linea.CodArticulo}): {respEntrada?.Error}", "API - Transferencia Stock Balanzas");
                                return;
                            }

                            // Temporal: log de EM de ajuste creada en ubicacionPesaje
                            LogErrorCorreo(me.DocNumOF, $"Entrada ajuste tolerancia OF {me.DocNumOF} OK - EM DocNum: {respEntrada.DocNum}, Id: {respEntrada.Id}, Articulo: {linea.CodArticulo}, Lote: {lote.Lote}, Cant: {cantidadEntrada}, DisponiblePrevio: {disponibleTransferible}, Destino: {ubicacionPesaje}", "API - Transferencia Stock Balanzas");
                        }

                        // Paso 2: Transferir el total difTolerancia (disponible previo + entrada si hubo) desde ubicacionPesaje hacia PROD (sin ubicación destino)
                        var tsAjuste = new TsBodegaMsg{
                            Responsable = $"Ajuste tolerancia pesaje OF {me.DocNumOF}",
                            CodArticulo = linea.CodArticulo,
                            Lote = lote.Lote,
                            JournalMemo = docNumTs > 0 ? docNumTs.ToString() : null, // DocNum de la TS de fraccionamiento padre
                            movimientos = new List<MovimientoTsMsg>{
                                new MovimientoTsMsg{
                                    Cantidad = difTolerancia,
                                    CodBodegaDesde = codBodegaDesde,
                                    UbicacionDesde = ubicacionPesaje,
                                    CodBodegaHasta = me.CodBodegaHasta,
                                    UbicacionHasta = null
                                }
                            }
                        };

                        var respAjuste = TransferToUbicaciones(tsAjuste);
                        if (respAjuste != null && !string.IsNullOrEmpty(respAjuste.Error))
                            LogErrorCorreo(me.DocNumOF, $"Error al transferir ajuste de tolerancia del lote {lote.Lote} ({linea.CodArticulo}): {respAjuste.Error}", "API - Transferencia Stock Balanzas");
                        else
                        {
                            if (respAjuste != null && respAjuste.DocNum > 0)
                            {
                                SetLogMovimientoPesaje(new MovimientoPesajeMsg
                                {
                                    DocNumTs = respAjuste.DocNum,
                                    DocNumOf = me.DocNumOF,
                                    Cantidad = difTolerancia,
                                    CantFraccionada = difTolerancia,      
                                    UbicacionDesde = ubicacionPesaje,
                                    UbicacionHasta = me.CodBodegaHasta,
                                    Lote = lote.Lote,
                                    CodArticulo = linea.CodArticulo
                                }, "Ajuste");
                            }
                            // Temporal: log de TS de ajuste creada
                            LogErrorCorreo(me.DocNumOF, $"Ajuste tolerancia OF {me.DocNumOF} transferido OK - TS DocNum: {respAjuste?.DocNum}, Id: {respAjuste?.Id}, Articulo: {linea.CodArticulo}, Lote: {lote.Lote}, Cant: {difTolerancia}, Origen: {ubicacionPesaje}, Destino: {me.CodBodegaHasta}", "API - Transferencia Stock Balanzas");
                        }
                    }
                    catch (Exception ex){
                        LogErrorCorreo(me.DocNumOF, $"Excepción al transferir ajuste de tolerancia del lote {lote.Lote} ({linea.CodArticulo}): {ex.Message}", "API - Transferencia Stock Balanzas");
                    }
                });
            });
        }

        private static string GetUbicacionPesajeFromIpBalanza(string ipBalanza)
        {
            //para hacer el mapero de las ips a las ubicaciones de pesaje
            //MailUtils.Send("jespin@jbp.com.ec", "IP Balanza: " + ipBalanza, "Se ha recibido una solicitud de pesaje desde la balanza con IP: " + ipBalanza);
            
            var ipsPifo= new List<string>() { "192.168.100.162" };
            foreach (var ip in ipsPifo)
            {
                if (ipBalanza == ip)
                    return "MAT1-PSJ1"; //ubicación de pesaje para la balanza de Pifo
            }
            ///Todo: agregar más ips de balanzas de puembo
            
            // por defecto retorna la ubicación de pesaje de pifo si la ip no está identificada
            return "MAT1-PSJ1";
        }

        private static void FinalizarLogPesaje(TsBalanzasMsg me)
        {
            var bc = new BaseCore();
            me.Lineas.ForEach(linea => {
                linea.Lotes.ForEach(lote => {
                    var sql = string.Format(@"
                    update JB_LOTES_PESAJE 
                    set FINALIZADO='Y'
                    where 
                        ID_ST=?
                        AND LOTE=?
                        AND COD_ARTICULO=?
                    ");
                    bc.Execute(sql, new Dictionary<string, object> {
                        {"@0", linea.IdSt },
                        {"@1",lote.Lote },
                        {"@2",linea.CodArticulo }
                    });
                });
            });
        }

        private static void CheckAllInsumosPesados(int docNumOF)
        {
            var sql = string.Format(@"
                select 
                 count(*)
                from 
                 ""JbpVw_OrdenFabricacionLinea"" t0 inner join
                 ""JbpVw_OrdenFabricacion"" t1 on t1.""Id""=t0.""IdOrdenFabricacion"" inner join
                 ""JbpVw_Insumos"" t2 on t2.""CodInsumo""=t0.""CodInsumo"" 
                where
                 t2.""TipoInsumo""='Artículo'
                 and lower(t2.""Insumo"") not like '%agua%' -- el agua no se fracciona
                 and t0.""CantidadPesada"" < t0.""CantidadPlanificada""     -- si aun no se ha fraccionado el valor es 0 o < CantidadPlanificada
                 and lower(t2.""UnidadMedida"") in ('kg', 'g', 'l')
                 and t1.""DocNum""=?
            ");
            var insumosPorPesar = new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> { { "@0", docNumOF } });
            if (insumosPorPesar == 0) { // se fraccionaron todos los insumos?
                SetOFPesada(docNumOF);
                EnviarCorreoFinalizacionPesaje(docNumOF);
            }
        }
        public static void EnviarCorreoFinalizacionPesaje(int docNumOF)
        {
            try
            {
                Task.Run(() =>
                {
                    var appName = "API - Transferencia Stock Balanzas"; 
                    try
                    {
                        string error = null;

                        DataTable tranferenciasDatos = getTranferenciasDataTableByOF(docNumOF);
                        var transferenciasHTML = armarHtmlTransferencias(tranferenciasDatos);
                        var ambiente = BaseCore.GetBddName();

                        var cuerpoMensaje = string.Format(@"
                            <div style=""font-family: Arial, Helvetica, sans-serif; font-size: 14px; color: #333; line-height: 1.5;"">
                                <p>Se ha finalizado el pesaje de la OF: <strong>{0}</strong> en ambiente: <strong>{1}</strong>.</p>
                                <p>Por favor imprimir la asignación de materiales a PROD.</p>
                                {2}
                            </div>",
                            docNumOF,
                            ambiente,
                            transferenciasHTML
                        );

                        TechTools.Net.MailUtils.Send(
                            conf.Default.EmailPesaje,
                            "Finalización de Pesaje de OF: " + docNumOF,
                            cuerpoMensaje,
                            ref error
                        );

                        if (!string.IsNullOrEmpty(error))
                        {
                            // Registrar error (log, DB, EventViewer, etc.)
                            LogErrorCorreo(docNumOF, error, appName);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Nunca dejes que la excepción escape del hilo
                        LogErrorCorreo(docNumOF, ex.ToString(), appName);
                        throw;
                    }
                });
            }
            catch { }
            
        }
        
        // obtiene todas las tranferencias de una ST dado una OF en un DataTable
        public static DataTable getTranferenciasDataTableByOF(int docNumOF){
            try{
                var bc = new BaseCore();
                var sql = @"
                SELECT
                    WTR1.""DocEntry"",
                    WTR1.""LineNum"",
                    WTR1.""BaseRef"",
                    WTR1.""BaseEntry"",
                    WTR1.""ItemCode"",
                    WTR1.""BaseLine"",
                    WTR1.""Dscription"",
                    LP.""LOTE"" AS ""Lote"",
                    OWTQ.""ToWhsCode"" AS DESTINO,
                    MLP.""CANTIDAD"" AS ""Quantity"",
                    WTR1.""U_jb_cant_fraccionada_pesaje"",
                    WTR1.""U_jb_dif_tolerancia""
                FROM ""JB_LOTES_PESAJE"" LP
                INNER JOIN ""JB_MOVIMIENTOS_LOTE_PESAJE"" MLP
                    ON MLP.""ID_LOTE_PESAJE"" = LP.""ID""
                INNER JOIN ""OWTR"" OWTR
                    ON OWTR.""DocNum"" = MLP.""DOC_NUM_TS""
                INNER JOIN ""WTR1"" WTR1
                    ON WTR1.""DocEntry"" = OWTR.""DocEntry""
                    AND WTR1.""ItemCode"" = LP.""COD_ARTICULO""
                    AND WTR1.""BaseEntry"" = LP.""ID_ST""
                    AND WTR1.""BaseType"" = 1250000001
                INNER JOIN ""OWTQ"" OWTQ
                    ON OWTQ.""DocEntry"" = WTR1.""BaseEntry""
                WHERE LP.""DOC_NUM_OF"" = ?
                ORDER BY
                    WTR1.""BaseRef"",
                    WTR1.""BaseLine"",
                    WTR1.""DocEntry"",
                    WTR1.""LineNum"",
                    LP.""LOTE""";

                return bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                    { "@0", docNumOF }
                });
            }
            catch (Exception ex){
                LogErrorCorreo(docNumOF, "Error al consultar transferencias en base de datos: " + ex.Message, "API - Transferencia Stock Balanzas");
                throw;
            }
        }

        // tabla HTML del reporte de tranferencias de pesaje
        private static string armarHtmlTransferencias(DataTable dt)
        {
            if (dt == null || dt.Rows.Count == 0)
                return "<p style='color: #666; font-style: italic; margin-top: 15px;'>No se encontraron transferencias registradas para esta orden de fabricación.</p>";

            var bc = new BaseCore();
            var sb = new StringBuilder();

            sb.Append("<div style='margin-top: 20px;'>");

            sb.Append(@"
                <div style=""padding: 10px 14px; margin-bottom: 15px; background-color: #f1f1f1; border-left: 4px solid #a1a1a1; color: #000000; font-size: 13px; border-radius: 3px;"">
                    Informe de los componentes pesados.
                </div>");

            sb.Append(@"
            <table style=""width: 100%; border-collapse: collapse; font-family: Arial, Helvetica, sans-serif; font-size: 13px; margin-top: 10px; border: 1px solid #dcdcdc;"">
                <thead>
                    <tr style=""background-color: #f2f2f2; color: #111111; text-align: left; border-bottom: 2px solid #a1a1a1;"">
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc; text-align: center;"">ST (DocNum)</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc; text-align: center;"">Línea</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc;"">Código</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc;"">Descripción</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc;"">Lote</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc; text-align: right;"">Cant. Requerida</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc; text-align: right;"">Cant. Fraccionada</th>
                        <th style=""padding: 9px 10px; border: 1px solid #dcdcdc; text-align: right;"">Dif. Tolerancia</th>
                    </tr>
                </thead>
                <tbody>");

            Func<DataRow, string> getGroupKey = row =>
            {
                if (dt.Columns.Contains("DocEntry") && dt.Columns.Contains("LineNum"))
                    return $"{row["DocEntry"]}|{row["LineNum"]}";

                return $"{row["BaseRef"]}|{row["BaseLine"]}|{row["ItemCode"]}";
            };

            var groupIndex = 0;
            string prevGroupKey = null;

            for (int i = 0; i < dt.Rows.Count; i++)
            {
                DataRow dr = dt.Rows[i];
                var baseRef = dr["BaseRef"] != null ? dr["BaseRef"].ToString() : "";
                var baseLine = dr["BaseLine"] != null ? dr["BaseLine"].ToString() : "";
                var itemCode = dr["ItemCode"] != null ? dr["ItemCode"].ToString() : "";
                var dscription = dr["Dscription"] != null ? dr["Dscription"].ToString() : "";
                var lote = dr.Table.Columns.Contains("Lote") && dr["Lote"] != null ? dr["Lote"].ToString() : "";
                var quantity = bc.GetDouble(dr["Quantity"]);
                var cantFraccionada = bc.GetDouble(dr["U_jb_cant_fraccionada_pesaje"]);
                var difTolerancia = bc.GetDouble(dr["U_jb_dif_tolerancia"]);

                var groupKey = getGroupKey(dr);
                var isGroupStart = i == 0 || groupKey != prevGroupKey;
                if (isGroupStart && i > 0)
                    groupIndex++;
                prevGroupKey = groupKey;

                var bgColor = groupIndex % 2 == 0 ? "#ffffff" : "#f9f9f9";

                var mergedCellsHtml = string.Empty;
                if (isGroupStart)
                {
                    int span = 1;
                    while (i + span < dt.Rows.Count && getGroupKey(dt.Rows[i + span]) == groupKey)
                        span++;

                    var rowspanAttr = span > 1 ? $" rowspan=\"{span}\"" : "";
                    var verticalAlign = span > 1 ? " vertical-align: middle;" : "";
                    mergedCellsHtml = string.Format(
                        @"<td{0} style=""padding: 8px 10px; border: 1px solid #e0e0e0; text-align: right;{1}"">{2:0.####}</td>
                        <td{0} style=""padding: 8px 10px; border: 1px solid #e0e0e0; text-align: right;{1}"">{3:0.####}</td>",
                        rowspanAttr,
                        verticalAlign,
                        cantFraccionada,
                        difTolerancia
                    );
                }

                sb.AppendFormat(@"
                    <tr style=""background-color: {0}; border-bottom: 1px solid #e0e0e0;"">
                        <td style=""padding: 8px 10px; border: 1px solid #e0e0e0; text-align: center;"">{1}</td>
                        <td style=""padding: 8px 10px; border: 1px solid #e0e0e0; text-align: center;"">{2}</td>
                        <td style=""padding: 8px 10px; border: 1px solid #e0e0e0; font-weight: bold;"">{3}</td>
                        <td style=""padding: 8px 10px; border: 1px solid #e0e0e0;"">{4}</td>
                        <td style=""padding: 8px 10px; border: 1px solid #e0e0e0;"">{5}</td>
                        <td style=""padding: 8px 10px; border: 1px solid #e0e0e0; text-align: right;"">{6:0.####}</td>
                        {7}
                    </tr>",
                    bgColor,
                    baseRef,
                    baseLine,
                    itemCode,
                    dscription,
                    lote,
                    quantity,
                    mergedCellsHtml
                );
            }

            sb.Append(@"
                </tbody>
            </table>
            </div>");

            return sb.ToString();
        }

        private static void LogErrorCorreo(int docNumOF, string err, string appName){
            try{
                UserBusiness.Log(new LogMsg
                {
                    AppName = appName,
                    Obs = err,
                    UserName = ""
                });
            }
            catch { }
            
        }

        private static void SetOFPesada(int docNumOF)
        {
            var sql = string.Format(@"
                update OWOR
                set ""U_JbFraccionadoPesaje""='SI'
                where ""DocNum""=?
            ");
            
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", docNumOF }
            });
        }
        private static TsFromPickingME Map(TsBalanzasMsg me, string ubicacionPesaje)
        {
            var ms = new TsFromPickingME();
            ms.Responsable = "Sistema Balanzas Espinoza Paez";
            ms.BodegaDestino = me.CodBodegaHasta;
            ms.BodegaOrigen=me.CodBodegaDesde;
            ms.Id=me.IdST;
            me.Lineas.ForEach(line => {
                if(ms.Id==0)
                    ms.Id=line.IdSt;
                var cantidadEnviada = 0.0;
                var lotes = new List<LoteComponenteMsg>();
                line.Lotes.ForEach(lote => { 
                    cantidadEnviada += lote.Cantidad;
                    var ubicaciones = new List<UbicacionCantidadMsg>();
                    ubicaciones.Add(new UbicacionCantidadMsg { 
                        Ubicacion=ubicacionPesaje,
                        IdUbicacion = BodegaBusiness.GetIdUbicacionByName(ubicacionPesaje),
                        Cantidad = lote.Cantidad,
                        U_jb_dif_tolerancia = lote.U_jb_dif_tolerancia,
                        U_jb_cant_fraccionada_pesaje = lote.U_jb_cant_fraccionada_pesaje,
                    });
                    lotes.Add(new LoteComponenteMsg
                    {
                        Lote = lote.Lote,
                        CantidadEnviada = lote.Cantidad,
                        Ubicaciones = ubicaciones,
                    });
                });
                ms.Componentes.Add(new ComponenteMsg { 
                   BodegaOrigen=me.CodBodegaDesde,
                   BodegaDestino = me.CodBodegaHasta,
                   CantidadEnviada = cantidadEnviada,
                   CodArticulo = line.CodArticulo,
                   LineNum = line.LineNumST,
                   Lotes=lotes,
                });
            });
            return ms;
        }

        private static void SetAsociadosSTEnComponentes(TsBalanzasMsg me)
        {
            if (me == null || me.DocNumOF==0)
                return;
            var sql = string.Format(@"
                select 
                 ""CodInsumo"",
                 ""IdST"",
                 ""LineNumST""
                from 
                 ""JbFn_OFsConTSaPesaje""(?)
            ");
            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0",me.DocNumOF }
            });
            foreach (DataRow dr in dt.Rows)
            {
                me.Lineas.ForEach(linea => {
                    if (linea.CodArticulo == dr["CodInsumo"].ToString()) {
                        linea.IdSt = bc.GetInt(dr["IdST"]);
                        linea.LineNumST = bc.GetInt(dr["LineNumST"]);
                    }
                });
            }
        }
        private static void SetCantidadPesadaByTS(TsBalanzasMsg me, bool rollback=false)
        {
            var idOf = OrdenFabricacionBusiness.GetIdByDocNum(me.DocNumOF);
            me.Lineas.ForEach(line =>
            {
                double cantidadPesada = 0;
                line.Lotes.ForEach(lote =>
                {
                    cantidadPesada += lote.U_jb_cant_fraccionada_pesaje;
                });
                var cp = new CantPesadaComponenteOF
                {
                    CantPesada = cantidadPesada,
                    IdOf = idOf,
                    CodArticulo = line.CodArticulo
                };
                BodegaBusiness.SetCantPesadaComponenteOF(cp, rollback);
            });
        }

        public static DocSapInsertadoMsg TransferFromPesajeToMat(TsFromPesajeToMatMsg me)
        {
            Monitor.Enter(control);
            try
            {
                var newMe = TransferenciaStockMsg.Map(me);
                var ms=TransferToUbicaciones(newMe);
                if (string.IsNullOrEmpty(ms.Error)){
                    var movimientos = TransferenciaStockMsg.Map(newMe, me.detalleLote.DocNumOf);
                    movimientos.ForEach(m => {
                        m.DocNumTs = ms.DocNum;
                        SetLogMovimientoPesaje(m, "Retorno");
                    });
                }
                return ms;
            }
            catch (Exception e) {
                return new DocSapInsertadoMsg { Error = e.Message };
            }
            finally
            {
                Monitor.Exit(control);
            }
        }

        

        private static int ManejarError(TsFromPickingME me, int numIntentos, bool esHijo, DocSapInsertadoMsg ms, Exception e)
        {
            if (e.Message == "You are not connected to a company" || e.Message.Contains("RPC_E_SERVERFAULT") || e.Message.Contains("ODBC"))
            {
                //me vuelvo a conectar y reproceso
                sapTransferenciaStock = null;
                numIntentos++;
                SendMessageToClient(me.ClientId, "Reintentando conexión a SAP (" + numIntentos + " intento)", eMessageType.Warning);
                ProcessTSFromST(me, numIntentos);
            }
            else
            {
                if (!esHijo)
                {
                    ms.Error = e.Message;
                    SendMessageToClient(me.ClientId, "Se hizo un reverso de la trasacción por Error: " + ms.Error, eMessageType.Error);
                    try
                    {
                        sapTransferenciaStock.RollBackTransaction();
                    }
                    catch { }// da error al hacer un rollback
                }
            }

            return numIntentos;
        }

        private static void procesarReservasOtrasOF(TsFromPickingME me, ComponenteMsg c, LoteComponenteMsg lote, SapTransferenciaStock sapTs)
        {
            SendMessageToClient(me.ClientId, "Identificando reservas de otras órdenes de Fabricación para el lote: " + lote.Lote);
            var cantidadesReservadasPorLote = GetCantidadesReservadasPorLote(me, c.CodArticulo, lote.Lote);
            if (cantidadesReservadasPorLote.Count > 0)
            {
                var msg = string.Format("Se ha encontrado {0} STs de {1} a {2} en las que se han hecho reservas de este lote!", cantidadesReservadasPorLote.Count, me.BodegaOrigen, me.BodegaDestino);
                SendMessageToClient(me.ClientId, msg, eMessageType.Warning);
            }
            if (cantidadesReservadasPorLote.Count > 0){
                
                cantidadesReservadasPorLote.ForEach(crl =>
                {
                    //Si es una OF diferente de la original
                    if (crl.DocNumOF != me.NumOF && crl.Cantidad <= Math.Round(c.CantidadEnviada-c.CantidadRequerida,4))
                    {
                        var msg = string.Format("Reserva Identificada: OF:{0}, ST:{1}, Cant:{2}", crl.DocNumOF, crl.DocNumST, crl.Cantidad);
                        SendMessageToClient(me.ClientId, msg, eMessageType.Warning);
                        var otraST = GetOtraST(crl, c, lote, me);
                          
                        msg = string.Format("Otra ST Generada");
                        SendMessageToClient(me.ClientId, msg);
                        var ms = ProcessTSFromST(otraST, 0, true,sapTs);
                        if (string.IsNullOrEmpty(ms.Error))
                        {
                            //se disminuye de la cantidad enviada la reserva
                            var cantidadEnviada = Math.Round(c.CantidadEnviada-crl.Cantidad,4);
                            c.CantidadEnviada = cantidadEnviada;
                            lote.CantidadEnviada = cantidadEnviada;
                        }
                        else
                        {
                            throw new Exception(ms.Error);
                        }
                    }
                });
            }
        }

        private static List<UbicacionCantidadMsg> QuitarCantidadOtraReserva(LoteComponenteMsg lote, double cantOtraReserva)
        {
            /*
             Este algoritmo hace una distribución de las cantidades en las ubicaciones del la OF original
             y las asigna a la OF de la otra Reserva
             */
            var ubicacionesOtraReserva = new List<UbicacionCantidadMsg>();
            var ubicacionesPorQuitarOfOriginal = new List<UbicacionCantidadMsg>();
            double cantPorAsignar = cantOtraReserva;
            //ordeno las ubicaciones de mayor a menor cantidad
            lote.Ubicaciones = lote.Ubicaciones.OrderByDescending(u => u.Cantidad).ToList();
            
            lote.Ubicaciones.ForEach(u =>{
                if (cantPorAsignar > 0) { //si la 1era ubicacion tiene mas de la cant
                    if (u.Cantidad >= cantPorAsignar)
                    {
                        //con esta ubicación se manda a psj la otra reserva
                        u.Cantidad -= cantPorAsignar;
                        ubicacionesOtraReserva.Add(new UbicacionCantidadMsg
                        {
                            IdUbicacion=u.IdUbicacion,
                            Ubicacion = u.Ubicacion,
                            Cantidad = cantPorAsignar
                        });
                        if(Math.Round(u.Cantidad,4)==0) //si se asigno toda la cantidad de la ubicación
                            ubicacionesPorQuitarOfOriginal.Add(u);
                        cantPorAsignar = 0;
                    }
                    else{
                        cantPorAsignar-=u.Cantidad; 
                        ubicacionesPorQuitarOfOriginal.Add(u);
                        ubicacionesOtraReserva.Add(u);
                    }
                }
            });
            if (ubicacionesPorQuitarOfOriginal.Count > 0) {
                ubicacionesPorQuitarOfOriginal.ForEach(uxq =>
                {
                    lote.Ubicaciones.RemoveAll(u=>u.Ubicacion==uxq.Ubicacion);
                });
            }
            return ubicacionesOtraReserva;
        }

        private static void ReservarLotesComponentes(TsFromPickingME me, SapTransferenciaStock sapTransferenciaStock)
        {
            StMsg stOFOriginal = GetCabeceraST(me);
            //Hago un barrido para las reservas de la OF original
            me.Componentes.ForEach(c =>
            {
                var linea = GetLineaST(c, stOFOriginal);
                c.Lotes.ForEach(lote =>
                {
                    linea.Lotes.Add(new LoteStMsg
                    {
                        Lote = lote.Lote,
                        Cantidad = lote.CantidadReservada
                    });

                    linea.Cantidad += lote.CantidadReservada;
                    var msg = string.Format("Reservando {4} lote {0} de la OF {1} de la bodega {2} a {3}",
                        lote.Lote, stOFOriginal.DocNumOF, stOFOriginal.BodegaOrigen, stOFOriginal.BodegaDestino, lote.CantidadReservada);
                    SendMessageToClient(me.ClientId, msg);
                });
                stOFOriginal.Lines.Add(linea);
            });

            var ms = SolicitudTransferenciaBusiness.Save(stOFOriginal, 0, sapTransferenciaStock);
            if (!string.IsNullOrEmpty(ms.Error))
            {
                SendMessageToClient(me.ClientId, ms.Error, eMessageType.Error);
                throw new Exception(ms.Error);
            }
            else
                SendMessageToClient(me.ClientId, "Reserva completada Correctamente con Id:" + ms.Id);
        }
        private static StMsg GetCabeceraST(TsFromPickingME me)
        {
            var stOFOriginal = new StMsg();
            stOFOriginal.BodegaOrigen = me.BodegaDestino; //PSJ
            stOFOriginal.BodegaDestino = me.BodegaProd; //PROD
            stOFOriginal.DocNumOF = me.NumOF;
            stOFOriginal.Comentarios = "Realizado desde la API - Picking Bodega (Responsable: "+me.Responsable+")";
            return stOFOriginal;
        }
        private static LineStMsg GetLineaST(ComponenteMsg c, StMsg stOFOriginal)
        {
            return new LineStMsg()
            {
                CodArticulo = c.CodArticulo,
                BodegaOrigen = stOFOriginal.BodegaOrigen,
                BodegaDestino = stOFOriginal.BodegaDestino,
                Cantidad = 0
            };
        }

        private static TsFromPickingME GetOtraST(CantidadesReservadasPorLoteMsg crl, ComponenteMsg componenteOriginal, LoteComponenteMsg loteMe, TsFromPickingME me)
        {
            
            var ms = new TsFromPickingME();
            ms.ClientId = me.ClientId;
            ms.Id=crl.IdSolicitudTraslado;
            ms.NumOF = crl.DocNumOF;
            ms.NumST = crl.DocNumST;
            ms.Responsable = me.Responsable;
            ms.BodegaOrigen= me.BodegaOrigen;
            ms.BodegaDestino= me.BodegaDestino;
            ms.BodegaProd = crl.BodegaDestino;
            var componente = new ComponenteMsg
            {
                CodArticulo = componenteOriginal.CodArticulo,
                CantidadEnviada = crl.Cantidad,
                CantidadRequerida = crl.Cantidad,
                BodegaOrigen = ms.BodegaOrigen,
                BodegaDestino = ms.BodegaDestino,
                LineNum = crl.LineNum,
            };
            var ubicacionesOtraST = QuitarCantidadOtraReserva(loteMe, crl.Cantidad);
            var lote = new LoteComponenteMsg { 
                Lote=loteMe.Lote,
                CantidadEnviada=crl.Cantidad,
                CantidadReservada = crl.Cantidad,
                Ubicaciones=ubicacionesOtraST
            };
            
            componente.Lotes.Add(lote);
            ms.Componentes.Add(componente);
            return ms;
        }

        private static List<CantidadesReservadasPorLoteMsg> GetCantidadesReservadasPorLote(TsFromPickingME me, string codArticulo, string lote)
        {
            var ms= new List<CantidadesReservadasPorLoteMsg>();
            var sql = string.Format(@"
                select 
                  distinct
                  t1.""DocNum"",
                  t1.""DocNumOrdenFabricacion"",  
                  t3.""Cantidad"",
                  t2.""BodegaDestino"",
                  t2.""IdSolicitudTraslado"",
                  t2.""LineNum""
                 from 
                  ""JbpVw_SolicitudTraslado"" t1 inner join
                  ""JbpVw_SolicitudTrasladoLinea"" t2 on t2.""IdSolicitudTraslado""=t1.""Id"" inner join
                  ""JbpVw_OperacionesLote"" t3 on t3.""IdDocBase""=t1.""Id"" 
   	                and t3.""IdTipoDocumento""=t1.""TipoObjeto""
 	                and t3.""CodArticulo""=t2.""CodArticulo""
 	                and t3.""DireccionTexto""='Asignada'
                 where
                  t3.""Lote""=?
                  and t3.""CodArticulo""=?
                  and t2.""LineStatus""='O'
                  and t2.""BodegaOrigen""= ? --otras reservas hechas por planificacion
            ");
            var bc = new BaseCore();
            var dt= bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0",lote }, {"@1",codArticulo }, {"@2",me.BodegaOrigen }
            });
            foreach (DataRow dr in dt.Rows) {
                ms.Add(new CantidadesReservadasPorLoteMsg
                { 
                    DocNumST= bc.GetInt(dr["DocNum"]),
                    DocNumOF= bc.GetInt(dr["DocNumOrdenFabricacion"]),
                    Cantidad = bc.GetDouble(dr["Cantidad"]),
                    Lote = lote,
                    BodegaDestino = dr["BodegaDestino"].ToString(),
                    IdSolicitudTraslado = bc.GetInt(dr["IdSolicitudTraslado"]),
                    LineNum = bc.GetInt(dr["LineNum"]),
                });
            }
            
            return ms;
        }

        private static void ConectarASap(string ClientId, SapTransferenciaStock sapTs=null)
        {
            if(sapTs == null)
                sapTs = sapTransferenciaStock;
            if (sapTs == null)
            {
                sapTs = new SapTransferenciaStock();
                sapTransferenciaStock = sapTs;
            }

            if (!sapTs.IsConected())
            {
                SendMessageToClient(ClientId, "Conectando a Sap...");
                if (!sapTs.Connect()) // cuando no se puede conectar es por que el obj sap se inhibe
                {
                    var errPrimerIntento = sapTs.GetLastErrorDescription();

                    SendMessageToClient(ClientId, $"No se pudo conectar ({errPrimerIntento}), reintentando conexión...");
                    sapTs = new SapTransferenciaStock(); //se reinicia el objeto para hacer otro intento de conexión
                    sapTransferenciaStock = sapTs;
                    if (!sapTs.Connect())
                    {
                        var detalleError = sapTs.GetLastErrorDescription();

                        if (string.IsNullOrWhiteSpace(detalleError))
                        {
                            detalleError = "Error desconocido de conexión";
                        }

                        sapTs = new SapTransferenciaStock();
                        sapTransferenciaStock = sapTs;
                        var error = $"Error al conectar con SAP: {detalleError}";
                        SendMessageToClient(ClientId, error, eMessageType.Error);
                        throw new Exception(error);
                    }
                }
                SendMessageToClient(ClientId, "Conectando a Sap correctamente");
            }
        }


        private static int GetIdSTFromDocNumOF(int docNum)
        {
            var sql = string.Format(@"
                select ""Id"" from ""vw_STConDocNumOF""
                where ""DocNumOF"" = ?
            ");
            var bc = new BaseCore();
            var dt = bc.GetDataTableByQuery(sql, new Dictionary<string, object> {
                {"@0",docNum }
            });
            if (dt.Rows.Count > 1)
                throw new Exception("La Orden de fabriación " + docNum + " tiene mas de una Solicitud de transferencia activa!!");
            if (dt.Rows.Count == 1)
                return bc.GetInt(dt.Rows[0]["Id"]);
            else
                return 0;
        }
        #endregion

        // app bodega
        public static DocSapInsertadoMsg TransferToUbicaciones(TsBodegaMsg me)
        {
            Monitor.Enter(control);
            try
            {
                if (sapTransferenciaStock == null)
                    sapTransferenciaStock = new SapTransferenciaStock();

                //se notifica al cliente las transacciones de la DIapi de SAP
                sapTransferenciaStock.onNotififacationMessage += (msg =>
                {
                    SendMessageToClient(me.ClientId, msg, eMessageType.Info);
                });
                me.Lote = QuitarCodArticuloDelLote(me.Lote);
                string error = null;
                me.movimientos.ForEach(movimiento => {
                    if (error == null) {
                        if (movimiento.UbicacionDesde == movimiento.UbicacionHasta)
                        {
                            error = "Error: La ubicación destino no puede ser igual a la de origen (" + movimiento.UbicacionDesde + ")";
                        }
                        if (error == null)
                        {
                            SendMessageToClient(me.ClientId, "Estableciendo Ids de ubicaciones");
                            if (!string.IsNullOrEmpty(movimiento.UbicacionDesde))
                            { //si se envia la ubicación destino explicitamente
                                movimiento.IdUbicacionDesde = BodegaBusiness.GetIdUbicacionByName(movimiento.UbicacionDesde);
                            }
                            if (!string.IsNullOrEmpty(movimiento.UbicacionHasta))
                            { //si se envia la ubicación destino explicitamente
                                movimiento.IdUbicacionHasta = BodegaBusiness.GetIdUbicacionByName(movimiento.UbicacionHasta);
                            }
                        }
                    }
                });
                if (error != null) {
                    return new DocSapInsertadoMsg
                    {
                        Error = error
                    };
                }
                SendMessageToClient(me.ClientId, "Trayendo estado del lote");
                var estadoLote = getEstadoLote(me);
                /*
                 solo se permiten hacer transferencias de stock en lotes liberados
                 Por esto para que desde bodega puedan mover los artículos temporalmente 
                 se cambia el estado del lote a liberado, luego se vuelve a poner el estado
                 anterior del lote
                */
                if (estadoLote != Convert.ToInt32(eEstadoLote.Liberado).ToString())
                {
                    SendMessageToClient(me.ClientId, "Poniendo temporalmente el lote como liberado");
                    PonerLoteTemporalmenteComoLiberado(me, estadoLote);
                }

                SendMessageToClient(me.ClientId, "Procesando Transferencia");

                ConectarASap(me.ClientId, sapTransferenciaStock);
                SendMessageToClient(me.ClientId, "Transfiriendo a ubicación destino...");
                var ms = sapTransferenciaStock.TranferirEntreUbicaciones(me);
                SendMessageToClient(me.ClientId, "Verificando consistencia de estado de lotes...");
                RegresarLotesAlEstadoAnterior();//vuelte al estado anterior
                if (string.IsNullOrEmpty(ms.Error))
                {
                    ms.DocNum = GetDocNumBYId(ms.Id);
                    SendMessageToClient(me.ClientId, "Transferencia Exitosa. Num SAP:" + ms.DocNum, eMessageType.Success);
                }
                else { 
                    throw new Exception(ms.Error);
                }
                return ms;
            }
            catch (Exception ex) {
                var error = "TransferenciaStockBusiness, TransferToUbicaciones:" + ex.Message;
                SendMessageToClient(me.ClientId, error, eMessageType.Error);
                return new DocSapInsertadoMsg
                {
                    Error = error
                };
            }
            finally
            {
                Monitor.Exit(control);
            }
        }
        
        private static void updateEstadoLoteOnBdd(string estado, string lote, string codArticulo)
        {
            var sql = string.Format(@"
             update OBTN
              set ""Status""=?
             where 
              ""DistNumber""=?
              and ""ItemCode""=?
            ");
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", estado }, {"@1",lote }, {"@2",codArticulo }
            });
        }
        private static void PonerLoteTemporalmenteComoLiberado(TsBodegaMsg me, string codEstadoOriginalLote)
        {
            RegistrarModificacionLote(me, codEstadoOriginalLote);
            updateEstadoLoteOnBdd(Convert.ToInt32(eEstadoLote.Liberado).ToString(), me.Lote, me.CodArticulo);

        }
        private static void RegistrarModificacionLote(TsBodegaMsg me, string codEstadoOriginalLote)
        {
            var sql = string.Format(@"
                insert into ""JB_MODIFICACION_ESTADO_LOTE""(
                 COD_ARTICULO,
                 LOTE,
                 COD_ESTADO_ORIGINAL,
                 FECHA
                ) 
                values(?,?,?,CURRENT_TIMESTAMP)
            ");
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", me.CodArticulo }, {"@1",me.Lote }, {"@2",codEstadoOriginalLote }
            });
        }


        private static void RegresarLotesAlEstadoAnterior()
        {
            //consulto todos los lotes que fueron modificados
            var sql = string.Format(@"
                select 
                 COD_ARTICULO,
                 LOTE,
                 COD_ESTADO_ORIGINAL
                from JB_MODIFICACION_ESTADO_LOTE
            ");
            var dt = new BaseCore().GetDataTableByQuery(sql,null);
            foreach (DataRow dr in dt.Rows)
            {
                var codArticulo = dr["COD_ARTICULO"].ToString();
                var lote = dr["LOTE"].ToString();
                var estadoOriginal = dr["COD_ESTADO_ORIGINAL"].ToString();
                updateEstadoLoteOnBdd(estadoOriginal, lote, codArticulo);
                BorrarRegistroActualizacion(codArticulo, lote);
            }
        }

        private static void BorrarRegistroActualizacion(string codArticulo, string lote)
        {
            var sql = string.Format(@"
                delete from JB_MODIFICACION_ESTADO_LOTE
                where 
                 COD_ARTICULO=?
                 and LOTE=?
            ");
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", codArticulo }, {"@1",lote }
            });
        }

        private static string QuitarCodArticuloDelLote(string lote)
        {
            //JB-230317151244&codArticulo=10500001
            if (!string.IsNullOrEmpty(lote) && lote.Contains("&")) { 
                var matrix = lote.Split('&');
                if (matrix.Count() == 2) { 
                    return matrix[0];
                }
            }
            return lote;
        }

        private static string getEstadoLote(TsBodegaMsg me)
        {
            var sql = string.Format(@"
             select ""Status""
             from OBTN
             where 
              ""DistNumber""=?
              and ""ItemCode""=?
            ");
            var ms=new BaseCore().GetScalarByQuery(sql, new Dictionary<string, object> {
             { "@0", me.Lote},
             { "@1", me.CodArticulo},
            });
            return ms;
        }
                
        private static void UpdateResponsableTS(string responsable, string id)
        {
            var sql = string.Format(@"
                update OWTR
                set ""Comments""='** Responsable Ingreso: ? **   ' ||  ""Comments""
                where ""DocEntry"" = ?
            ");
            new BaseCore().Execute(sql, new Dictionary<string, object> {
                {"@0", responsable }, {"@1",id }
            });
        }

        private static int GetDocNumBYId(string id)
        {
            var sql = string.Format(@"
            select
             ""DocNum""
            from
             ""JbpVw_TransferenciaStock""
            where
             ""Id"" = ?
            ");
            return new BaseCore().GetIntScalarByQuery(sql, new Dictionary<string, object> { { "@0", id} });
        }
    }
}
