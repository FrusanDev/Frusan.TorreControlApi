using System;
using System.Configuration;
using System.Data;
using System.Data.Common;
using Microsoft.Practices.EnterpriseLibrary.Data;
using Microsoft.Practices.EnterpriseLibrary.Data.Configuration;

namespace TorreControl.DAL
{
    public class SpWtspSendMessageDAL : ISpWtspSendMessageDAL
    {
        #region ISpWtspSendMessageDAL Implementation

        /// <summary>
        /// Envía un mensaje de WhatsApp a un grupo o teléfono mediante el SP SpWtspSendMessage (chip 1-2)
        /// </summary>
        /// <param name="grupoId">ID del grupo (xxxx@g.us) o teléfono destino</param>
        /// <param name="body">Texto del mensaje</param>
        /// <returns>Primera columna de la primera fila que devuelve el SP (columna RESPUESTA), o null si no devuelve filas</returns>
        public string EnviarMensajeWhatsapp(string grupoId, string body)
        {
            var databaseSetting = (DatabaseSettings)ConfigurationManager.GetSection("dataConfiguration");
            Database database = DatabaseFactory.CreateDatabase(databaseSetting.DefaultDatabase);

            DbCommand cmd = database.GetStoredProcCommand("SpWtspSendMessage");
            database.AddInParameter(cmd, "@GrupoId", DbType.String, grupoId);
            database.AddInParameter(cmd, "@Body", DbType.String, body);

            using (DbConnection connection = database.CreateConnection())
            {
                connection.Open();
                DbTransaction transaction = connection.BeginTransaction();

                try
                {
                    string respuesta = LeerRespuesta(database, cmd, transaction);
                    transaction.Commit();
                    return respuesta;
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Envía un mensaje de WhatsApp a un grupo usando una instancia y token específicos,
        /// mediante el SP SpWtspSendMessageEx (@Instancia, @Token, @GrupoId, @Body)
        /// </summary>
        /// <param name="instancia">Instancia del proveedor de WhatsApp (p.ej. instance196600)</param>
        /// <param name="token">Token de la instancia (viene de appSettings, nunca del código)</param>
        /// <param name="grupoId">ID del grupo destino (xxxxxxxxxxxxxxxxxx@g.us)</param>
        /// <param name="body">Texto del mensaje</param>
        /// <returns>Primera columna de la primera fila que devuelve el SP (columna RESPUESTA), o null si no devuelve filas</returns>
        public string EnviarMensajeWhatsappEx(string instancia, string token, string grupoId, string body)
        {
            var databaseSetting = (DatabaseSettings)ConfigurationManager.GetSection("dataConfiguration");
            Database database = DatabaseFactory.CreateDatabase(databaseSetting.DefaultDatabase);

            DbCommand cmd = database.GetStoredProcCommand("SpWtspSendMessageEx");
            database.AddInParameter(cmd, "@Instancia", DbType.String, instancia);
            database.AddInParameter(cmd, "@Token", DbType.String, token);
            database.AddInParameter(cmd, "@GrupoId", DbType.String, grupoId);
            database.AddInParameter(cmd, "@Body", DbType.String, body);

            using (DbConnection connection = database.CreateConnection())
            {
                connection.Open();
                DbTransaction transaction = connection.BeginTransaction();

                try
                {
                    string respuesta = LeerRespuesta(database, cmd, transaction);
                    transaction.Commit();
                    return respuesta;
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Ejecuta el SP de envío y lee la respuesta que devuelve el CLR (columna RESPUESTA de la primera fila).
        /// Antes se usaba ExecuteNonQuery, que descartaba esa respuesta.
        /// </summary>
        /// <param name="database">Base de datos Enterprise Library</param>
        /// <param name="cmd">Comando del SP ya con sus parámetros</param>
        /// <param name="transaction">Transacción en curso</param>
        /// <returns>Texto de la respuesta, o null si el SP no devuelve filas</returns>
        private static string LeerRespuesta(Database database, DbCommand cmd, DbTransaction transaction)
        {
            using (IDataReader reader = database.ExecuteReader(cmd, transaction))
            {
                if (reader.Read() && reader.FieldCount > 0 && !reader.IsDBNull(0))
                    return Convert.ToString(reader.GetValue(0));
            }

            return null;
        }

        #endregion

        #region IDisposable Implementation

        ~SpWtspSendMessageDAL()
        {
            this.Dispose(false);
        }

        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
        }

        #endregion
    }
}
