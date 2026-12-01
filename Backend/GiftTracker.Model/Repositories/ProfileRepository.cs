using GiftTracker.Model.Entities;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace GiftTracker.Model.Repositories;

public class ProfileRepository : BaseRepository
{
    public ProfileRepository(IConfiguration configuration) : base(configuration) { }

    // passwordhash is never selected, so it can't be sent back by the API by mistake
    public Profile? GetProfileById(int id)
    {
        NpgsqlConnection? dbConn = null;
        try
        {
            dbConn = new NpgsqlConnection(ConnectionString);
            var cmd = dbConn.CreateCommand();
            cmd.CommandText = "select id, fullname, email, dateofbirth, profilepictureurl, createdat from profile where id = @id";
            cmd.Parameters.Add("@id", NpgsqlDbType.Integer).Value = id;
            using var data = GetData(dbConn, cmd);
            if (data.Read())
            {
                return ReadProfile(data);
            }
            return null;
        }
        finally
        {
            dbConn?.Close();
        }
    }

    public List<Profile> GetProfiles()
    {
        NpgsqlConnection? dbConn = null;
        var profiles = new List<Profile>();
        try
        {
            dbConn = new NpgsqlConnection(ConnectionString);
            var cmd = dbConn.CreateCommand();
            cmd.CommandText = "select id, fullname, email, dateofbirth, profilepictureurl, createdat from profile order by id";
            using var data = GetData(dbConn, cmd);
            while (data.Read()) // every time the loop runs it reads the next row
            {
                profiles.Add(ReadProfile(data));
            }
            return profiles;
        }
        finally
        {
            dbConn?.Close();
        }
    }

    // Log-in: returns the profile if the email exists and the password matches its hash, otherwise null.
    // Same approach as AuthRepository in Lecture 10: the password is checked inside the database with
    // pgcrypto's crypt(), so the hash is never read into C# and never put into the Profile object.
    public Profile? CheckLogin(string email, string password)
    {
        NpgsqlConnection? dbConn = null;
        try
        {
            dbConn = new NpgsqlConnection(ConnectionString);
            var cmd = dbConn.CreateCommand();
            // lower() on both sides: emails are unique regardless of capital letters.
            // crypt(@password, passwordhash) hashes the typed password with the salt stored inside the
            // existing hash; it only equals passwordhash if the password is right.
            cmd.CommandText = @"
                select id, fullname, email, dateofbirth, profilepictureurl, createdat
                from profile
                where lower(email) = lower(@email)
                and passwordhash = crypt(@password, passwordhash)";
            cmd.Parameters.AddWithValue("@email", NpgsqlDbType.Text, email);
            cmd.Parameters.AddWithValue("@password", NpgsqlDbType.Text, password);
            using var data = GetData(dbConn, cmd);
            // A row only comes back when both the email and the password match
            if (data.Read())
            {
                return ReadProfile(data);
            }
            return null;
        }
        finally
        {
            dbConn?.Close();
        }
    }

    // Adds a new profile row and returns the id the database gave it
    public int InsertProfile(Profile p)
    {
        NpgsqlConnection? dbConn = null;
        try
        {
            dbConn = new NpgsqlConnection(ConnectionString);
            var cmd = dbConn.CreateCommand();
            cmd.CommandText = @"
                insert into profile
                (fullname, email, passwordhash, dateofbirth, profilepictureurl)
                values
                (@fullname, @email, crypt(@password, gen_salt('bf', 10)), @dateofbirth, @profilepictureurl)
                returning id";
            cmd.Parameters.AddWithValue("@fullname", NpgsqlDbType.Text, p.FullName);
            cmd.Parameters.AddWithValue("@email", NpgsqlDbType.Text, p.Email);
            cmd.Parameters.AddWithValue("@dateofbirth", NpgsqlDbType.Date, p.DateOfBirth);
            cmd.Parameters.AddWithValue("@profilepictureurl", NpgsqlDbType.Text, DbValue(p.ProfilePictureUrl));
            // Never store the plain password – the database hashes it with bcrypt (pgcrypto, Lecture 10):
            // gen_salt('bf', 10) makes a new random salt, crypt() hashes the password with it.
            // The 10 is bcrypt's cost (work factor): Lecture 10's gen_salt('bf') defaults to 6, and 10 matches
            // the test data – each step up doubles the work, which slows down password guessing.
            cmd.Parameters.AddWithValue("@password", NpgsqlDbType.Text, p.Password!);
            return InsertAndGetId(dbConn, cmd);
        }
        finally
        {
            dbConn?.Close();
        }
    }

    // Updates the profile details. The password is not changed here.
    public bool UpdateProfile(Profile p)
    {
        NpgsqlConnection? dbConn = null;
        try
        {
            dbConn = new NpgsqlConnection(ConnectionString);
            var cmd = dbConn.CreateCommand();
            cmd.CommandText = @"
                update profile set
                fullname = @fullname,
                email = @email,
                dateofbirth = @dateofbirth,
                profilepictureurl = @profilepictureurl
                where id = @id";
            cmd.Parameters.AddWithValue("@fullname", NpgsqlDbType.Text, p.FullName);
            cmd.Parameters.AddWithValue("@email", NpgsqlDbType.Text, p.Email);
            cmd.Parameters.AddWithValue("@dateofbirth", NpgsqlDbType.Date, p.DateOfBirth);
            cmd.Parameters.AddWithValue("@profilepictureurl", NpgsqlDbType.Text, DbValue(p.ProfilePictureUrl));
            cmd.Parameters.AddWithValue("@id", NpgsqlDbType.Integer, p.Id);
            return UpdateData(dbConn, cmd);
        }
        finally
        {
            dbConn?.Close();
        }
    }

    // Deletes a profile. The foreign keys cascade to their connections, invites, the occasions they
    // made or receive (with those gifts), the gifts they buy, and their group_member rows.
    // Problem the cascade can't solve: gift.splitcount is a stored number, so when a friend who was
    // splitting someone else's gift is deleted, their group_member row goes but splitcount stays –
    // and everyone else's share (price / splitcount) would show too little.
    // Fix: a transaction (as in GiftGroupRepository.InsertGiftGroup) that first lowers splitcount by 1
    // on exactly those gifts, then deletes the profile. "All or nothing": if the delete fails, the
    // lowered splitcounts are undone too.
    public bool DeleteProfile(int id)
    {
        NpgsqlConnection? dbConn = null;
        try
        {
            dbConn = new NpgsqlConnection(ConnectionString);
            dbConn.Open();
            using var transaction = dbConn.BeginTransaction();

            // Step 1: only gifts this person SPLITS with a friend – they are a member of the gift's group
            // but not its buyer (the buyer is the owner; the buyer's own gifts are deleted by the cascade).
            // Someone who only shares an occasion (an invite) has no group_member row, so no gift is touched.
            // splitcount > 1 keeps chk_gift_splitcount (splitcount >= 1) true.
            // Past occasions are skipped: they are locked history (same rule as Occasion.IsPast() – the date
            // is before today), so a past gift keeps the share people actually paid, even after a friend
            // who split it deletes their account.
            var splitCmd = dbConn.CreateCommand();
            splitCmd.Transaction = transaction;
            splitCmd.CommandText = @"
                update gift set splitcount = splitcount - 1
                where buyerid <> @id
                and splitcount > 1
                and occasionid in (select id from occasion where eventdate >= current_date)
                and id in (
                    select gg.giftid
                    from gift_group gg
                    join group_member m on m.groupid = gg.id
                    where m.profileid = @id)";
            splitCmd.Parameters.AddWithValue("@id", NpgsqlDbType.Integer, id);
            splitCmd.ExecuteNonQuery();

            // Step 2: delete the profile; the foreign keys cascade to everything that belongs to it
            var cmd = dbConn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "delete from profile where id = @id";
            cmd.Parameters.AddWithValue("@id", NpgsqlDbType.Integer, id);
            bool deleted = cmd.ExecuteNonQuery() == 1;

            // No row deleted (e.g. the profile was deleted a moment ago): undo step 1 as well, so nothing changes
            if (!deleted)
            {
                transaction.Rollback();
                return false;
            }

            transaction.Commit(); // only now are both steps saved
            return true;
        }
        finally
        {
            dbConn?.Close();
        }
    }

    // Turns one row from the database into a Profile object
    private static Profile ReadProfile(NpgsqlDataReader data)
    {
        return new Profile(Convert.ToInt32(data["id"]))
        {
            FullName = Convert.ToString(data["fullname"])!,
            Email = Convert.ToString(data["email"])!,
            DateOfBirth = ReadDate(data, "dateofbirth"),
            ProfilePictureUrl = ReadNullableString(data, "profilepictureurl"),
            CreatedAt = Convert.ToDateTime(data["createdat"])
        };
    }
}
